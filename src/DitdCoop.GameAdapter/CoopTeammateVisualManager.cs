using System;
using System.Collections.Generic;
using System.Linq;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdFramework;
using Il2Cpp;
using Il2CppTMPro;
using MelonLoader;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace DitdCoop.GameAdapter;

/// <summary>单个队友纯视觉替身运行时状态，供 HUD 与 DevBridge 查询。</summary>
public sealed class TeammateAvatarSnapshot
{
    public int PlayerId { get; init; }
    public string CharacterName { get; init; } = string.Empty;
    public string PlayerName { get; init; } = string.Empty;
    public string RenderMode { get; init; } = "sprite_fallback";
    public bool SpriteDriven { get; init; }
    public bool CloneMode { get; init; }
    public string SpriteName { get; init; } = string.Empty;
    public float WorldX { get; init; }
    public float WorldY { get; init; }
    public float WorldZ { get; init; }
    public float ScreenX { get; init; }
    public float ScreenY { get; init; }
    public float BodyScreenX { get; init; }
    public float BodyScreenY { get; init; }
    public float HeadScreenX { get; init; }
    public float HeadScreenY { get; init; }
    public float FootScreenX { get; init; }
    public float FootScreenY { get; init; }
    public int OrderIndex { get; init; }
    public bool IsDowned { get; init; }
    public bool IsHighlighted { get; init; }
    public bool OnScreen { get; init; }
    public bool HeadCanvasClone { get; init; }
    public string HeadHeartMode { get; init; } = "fallback";
    public string HeadHpText { get; init; } = "0";
    public bool HeadBlockVisible { get; init; }
    public string HeadBlockText { get; init; } = "0";
}

/// <summary>
/// 战场并排队友纯视觉替身管理器：
/// 首选克隆本地 visualEntity 层级并剥离全部业务脚本，保留原生 Animator/SpriteRenderer 路径与阴影；
/// 克隆不可用时按捕获的精确父子路径手工还原。绝不触碰 BattleInfo.Player 或 DiceManager 语义。
/// </summary>
public sealed class CoopTeammateVisualManager : System.IDisposable
{
    private const float LerpDurationSeconds = 0.22f;
    private const float ReachedEpsilonSqr = 0.0004f;

    private sealed class PathSegment
    {
        public string Name = string.Empty;
        public Vector3 LocalPosition;
        public Quaternion LocalRotation = Quaternion.identity;
        public Vector3 LocalScale = Vector3.one;
    }

    private sealed class AvatarEntry
    {
        public int PlayerId;
        public string CharacterName = string.Empty;
        public string PlayerName = string.Empty;
        public GameObject? Go;
        public SpriteRenderer? Renderer;
        public Animator? Animator;
        public string RenderMode = "sprite_fallback";
        public bool CloneMode;
        public bool SpriteDriven;
        public int FramesAlive;
        public IntPtr UnlockableSpritePtr;
        public Vector3 VisualOffset;
        public Quaternion BaseRotation = Quaternion.identity;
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
        public bool SpriteMissingLogged;
        // 原生 EntityCanvas 克隆头顶血心/蓝盾运行时引用
        public GameObject? HeadCanvasGo;
        public bool HeadCanvasClone;
        public string HeadHeartMode = "fallback";
        public Image? HeadHeartImage;
        public readonly List<Image> HeadHeartLiquidImages = new();
        public GameObject? HeadBlockRoot;
        public Image? HeadBlockImage;
        public readonly List<TMP_Text> HeadHpTexts = new();
        public readonly List<TMP_Text> HeadBlockTexts = new();
        public CustomText? HeadHpCustomText;
        public CustomText? HeadBlockCustomText;
        public bool HeadUseCustomText;
        public readonly List<KeyValuePair<Graphic, Color>> HeadBaseGraphicColors = new();
        public int HeadAppliedHp = -1;
        public int HeadAppliedMaxHp = -1;
        public int HeadAppliedBlock = -1;
        public bool? HeadAppliedDowned;
        public string HeadAppliedHpText = string.Empty;
        public string HeadAppliedBlockText = string.Empty;
        public bool? HeadAppliedBlockVisible;
    }

    private readonly CoopRuntimeController _controller;
    private readonly Dictionary<int, AvatarEntry> _avatars = new();
    private bool _hasLocalOrigin;
    private Vector3 _localOriginPos;
    private SpriteRenderer? _localRenderer;
    private int _localBaseSortingOrder;
    private int _localBaseSortingLayerId;
    private bool _localSortingCached;
    private int _localAppliedOrderIndex = -1;
    private bool _localReachedSlot;
    private readonly GiftPointerTracker _giftTracker = new();
    private int _localOrderIndex;
    private bool _disposed;

    // 克隆/回退所需的本地原生素材与层级信息
    private GameObject? _localVisualSourceGo;
    private Vector3 _visualSourceOffset;
    private Quaternion _visualSourceRotation = Quaternion.identity;
    private Vector3 _visualSourceScale = Vector3.one;
    private string[] _sourceSpritePath = Array.Empty<string>();
    private Vector3 _fallbackRootOffset;
    private Quaternion _fallbackRootRotation = Quaternion.identity;
    private Vector3 _fallbackRootScale = Vector3.one;
    private List<PathSegment> _fallbackSpritePath = new();
    private Sprite? _fallbackSprite;
    private Sprite? _localHealthSprite;
    private Sprite? _localBlockSprite;
    private Vector2 _headScreenOffset = new Vector2(0f, 120f);
    private bool _headOffsetCaptured;
    private Color _localRendererColor = Color.white;
    private Material? _localSharedMaterial;
    // 原生 EntityCanvas 克隆源信息
    private GameObject? _sourceEntityCanvasGo;
    private Vector3 _headCanvasOffset;
    private Quaternion _headCanvasRotation = Quaternion.identity;
    private Vector3 _headCanvasScale = Vector3.one;
    private int _sourceHeadSortingLayerId;
    private int _sourceHeadSortingOrder;
    private Camera? _sourceHeadWorldCamera;
    private bool _hasNativeHeadSource;

    public CoopTeammateVisualManager(CoopRuntimeController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public bool IsActive => _hasLocalOrigin || _avatars.Count > 0;
    public bool GiftHighlightActive => _giftTracker.GiftHighlightActive;
    public int SelectedGiftHandIndex => _giftTracker.SelectedHandIndex;
    public string SelectedDiceType => _giftTracker.SelectedDiceType;
    public int SelectedFaceValue => _giftTracker.SelectedFaceValue;
    public int PreviousSelectedGiftHandIndex => _giftTracker.PreviousSelectedHandIndex;
    public bool GiftDragActive => _giftTracker.DragActive;
    public int LastReleaseGiftHandIndex => _giftTracker.LastReleaseHandIndex;
    public int LocalOrderIndex => _localOrderIndex;
    public int AvatarCount => _avatars.Count;
    public Sprite? NativeHealthSprite => _localHealthSprite;
    public Sprite? NativeBlockSprite => _localBlockSprite;
    public bool HasNativeHeadCanvasSource => _hasNativeHeadSource && _sourceEntityCanvasGo != null && _sourceEntityCanvasGo.Pointer != IntPtr.Zero;

    /// <summary>统计场景内真实 EntityCanvas 组件数量，用于验收克隆体未遗留业务组件。</summary>
    public static int CountSceneEntityCanvases()
    {
        try
        {
            EntityCanvas[]? all = UnityEngine.Object.FindObjectsOfType<EntityCanvas>(true);
            return all != null ? all.Length : 0;
        }
        catch
        {
            try
            {
                EntityCanvas[]? all = UnityEngine.Object.FindObjectsOfType<EntityCanvas>();
                return all != null ? all.Length : 0;
            }
            catch { return 0; }
        }
    }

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
            float bx = sx;
            float by = sy;
            float hx = sx + _headScreenOffset.x;
            float hy = sy + _headScreenOffset.y;
            if (entry.HeadCanvasClone && entry.HeadCanvasGo != null && entry.HeadCanvasGo.Pointer != IntPtr.Zero)
            {
                try { ProjectWorld(entry.HeadCanvasGo.transform.position, out hx, out hy, out _); }
                catch { }
            }
            string spriteName = string.Empty;
            try { spriteName = entry.Renderer?.sprite?.name ?? string.Empty; } catch { }
            list.Add(new TeammateAvatarSnapshot
            {
                PlayerId = entry.PlayerId,
                CharacterName = entry.CharacterName,
                PlayerName = entry.PlayerName,
                RenderMode = entry.RenderMode,
                SpriteDriven = entry.SpriteDriven,
                CloneMode = entry.CloneMode,
                SpriteName = spriteName,
                WorldX = entry.CurrentPos.x,
                WorldY = entry.CurrentPos.y,
                WorldZ = entry.CurrentPos.z,
                ScreenX = sx,
                ScreenY = sy,
                BodyScreenX = bx,
                BodyScreenY = by,
                HeadScreenX = hx,
                HeadScreenY = hy,
                FootScreenX = fx,
                FootScreenY = fy,
                OrderIndex = entry.OrderIndex,
                IsDowned = entry.IsDowned,
                IsHighlighted = _giftTracker.GiftHighlightActive,
                OnScreen = onScreen && footOnScreen,
                HeadCanvasClone = entry.HeadCanvasClone,
                HeadHeartMode = entry.HeadHeartMode,
                HeadHpText = entry.HeadAppliedHpText,
                HeadBlockVisible = entry.HeadAppliedBlockVisible ?? false,
                HeadBlockText = entry.HeadAppliedBlockText,
            });
        }
        return list;
    }

    public bool TryGetAvatarScreen(int playerId, out float screenX, out float screenY, out bool onScreen)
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
            _localAppliedOrderIndex = -1;
            _localReachedSlot = false;
            _localRenderer = null;
            _localSortingCached = false;
            _localVisualSourceGo = null;
            _sourceSpritePath = Array.Empty<string>();
            _fallbackSpritePath = new List<PathSegment>();
            _localHealthSprite = null;
            _localBlockSprite = null;
            _headOffsetCaptured = false;
            _headScreenOffset = new Vector2(0f, 120f);
            _sourceEntityCanvasGo = null;
            _hasNativeHeadSource = false;
            _headCanvasOffset = Vector3.zero;
            _headCanvasRotation = Quaternion.identity;
            _headCanvasScale = Vector3.one;
            _sourceHeadSortingLayerId = 0;
            _sourceHeadSortingOrder = 0;
            _sourceHeadWorldCamera = null;
            _visualSourceOffset = Vector3.zero;
            _visualSourceRotation = Quaternion.identity;
            _visualSourceScale = Vector3.one;
            _fallbackRootOffset = Vector3.zero;
            _fallbackRootRotation = Quaternion.identity;
            _fallbackRootScale = Vector3.one;

            try
            {
                VisualEntity? visual = localPlayer.visualEntity;
                if (visual != null)
                {
                    _localVisualSourceGo = visual.gameObject;
                    try
                    {
                        if (_localVisualSourceGo != null)
                        {
                            Transform vt = _localVisualSourceGo.transform;
                            _visualSourceOffset = vt.position - _localOriginPos;
                            _visualSourceRotation = vt.rotation;
                            _visualSourceScale = vt.lossyScale;
                        }
                    }
                    catch (Exception ex) { MelonLogger.Warning($"[CoopTeammateVisual] capture visual source transform failed: {ex.Message}"); }

                    SpriteRenderer? renderer = visual.entitySpriteRenderer;
                    if (renderer != null && renderer.Pointer != IntPtr.Zero)
                    {
                        _localRenderer = renderer;
                        _localBaseSortingOrder = renderer.sortingOrder;
                        _localBaseSortingLayerId = renderer.sortingLayerID;
                        _localSortingCached = true;
                        try { _localRendererColor = renderer.color; } catch { }
                        try { _localSharedMaterial = renderer.sharedMaterial; } catch { }
                        _fallbackSprite = renderer.sprite;
                        if (visual.gameObject != null)
                            _sourceSpritePath = BuildRelativePath(visual.gameObject.transform, renderer.transform);
                    }

                    Animator? animator = visual.animator;
                    if (animator != null && animator.Pointer != IntPtr.Zero && animator.transform != null)
                    {
                        try
                        {
                            _fallbackRootOffset = animator.transform.position - _localOriginPos;
                            _fallbackRootRotation = animator.transform.rotation;
                            _fallbackRootScale = animator.transform.lossyScale;
                        }
                        catch { }
                        if (renderer != null && renderer.Pointer != IntPtr.Zero && renderer.transform != null)
                            _fallbackSpritePath = CapturePathFromAncestor(animator.transform, renderer.transform);
                    }
                    else if (renderer != null && renderer.Pointer != IntPtr.Zero && renderer.transform != null && visual.gameObject != null)
                    {
                        _fallbackRootOffset = visual.transform.position - _localOriginPos;
                        _fallbackRootRotation = visual.transform.rotation;
                        _fallbackRootScale = visual.transform.lossyScale;
                        _fallbackSpritePath = CapturePathFromAncestor(visual.transform, renderer.transform);
                    }
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] capture local visual failed: {ex.Message}");
            }

            CaptureNativeEntityCanvas(localPlayer);
            MelonLogger.Msg($"[CoopTeammateVisual] captured local origin ({_localOriginPos.x:F2},{_localOriginPos.y:F2},{_localOriginPos.z:F2}) visualSource={(_localVisualSourceGo != null)} spritePath={string.Join("/", _sourceSpritePath)} fallbackPath={string.Join("/", _fallbackSpritePath.Select(s => s.Name))} headOffset=({_headScreenOffset.x:F0},{_headScreenOffset.y:F0})");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] CaptureLocalOrigin failed: {ex.Message}");
            _hasLocalOrigin = true;
            _localOriginPos = Vector3.zero;
        }
    }

    private void CaptureNativeEntityCanvas(Player localPlayer)
    {
        try
        {
            EntityCanvas? canvas = null;
            try { canvas = localPlayer.MyEntityCanvas; } catch (Exception ex) { MelonLogger.Warning($"[CoopTeammateVisual] MyEntityCanvas failed: {ex.Message}"); }
            if (canvas == null)
            {
                try { canvas = localPlayer.visualEntity?.entityCanvas; } catch { }
            }
            if (canvas == null || canvas.Pointer == IntPtr.Zero) return;

            try
            {
                _sourceEntityCanvasGo = canvas.gameObject;
                if (_sourceEntityCanvasGo != null && _sourceEntityCanvasGo.Pointer != IntPtr.Zero)
                {
                    Transform ct = canvas.transform;
                    _headCanvasOffset = ct.position - _localOriginPos;
                    _headCanvasRotation = ct.rotation;
                    _headCanvasScale = ct.lossyScale;
                    Canvas? srcCanvas = null;
                    try { srcCanvas = canvas.canvas; } catch { }
                    if (srcCanvas == null)
                    {
                        try { srcCanvas = canvas.GetComponentInParent<Canvas>(); } catch { }
                    }
                    if (srcCanvas != null && srcCanvas.Pointer != IntPtr.Zero)
                    {
                        _sourceHeadSortingLayerId = srcCanvas.sortingLayerID;
                        _sourceHeadSortingOrder = srcCanvas.sortingOrder;
                        try { _sourceHeadWorldCamera = srcCanvas.worldCamera; } catch { }
                    }
                    _hasNativeHeadSource = true;
                    MelonLogger.Msg($"[CoopTeammateVisual] captured native EntityCanvas source go={_sourceEntityCanvasGo.name} offset=({_headCanvasOffset.x:F2},{_headCanvasOffset.y:F2},{_headCanvasOffset.z:F2}) sort={_sourceHeadSortingLayerId}/{_sourceHeadSortingOrder}");
                }

                var healthImage = canvas.healthImage;
                if (healthImage != null && healthImage.Pointer != IntPtr.Zero)
                {
                    Sprite? hs = healthImage.sprite;
                    if (hs != null && hs.Pointer != IntPtr.Zero) _localHealthSprite = hs;
                    RectTransform? rt = healthImage.rectTransform;
                    ProjectWorld(_localOriginPos, out float rootScreenX, out float rootScreenY, out _);
                    if (rt != null && rt.Pointer != IntPtr.Zero)
                    {
                        Vector3 pos = rt.position;
                        bool overlay = false;
                        try
                        {
                            Canvas? cv = canvas.canvas;
                            if (cv != null && cv.Pointer != IntPtr.Zero)
                                overlay = cv.renderMode == RenderMode.ScreenSpaceOverlay;
                        }
                        catch { }
                        Vector3 screenPos = pos;
                        if (!overlay)
                        {
                            Camera? cam = Camera.main;
                            if (cam != null && cam.Pointer != IntPtr.Zero)
                                screenPos = cam.WorldToScreenPoint(pos);
                            else
                                overlay = true;
                        }
                        if (overlay || (screenPos.x > -64f && screenPos.x < Screen.width + 64f && screenPos.y > -64f && screenPos.y < Screen.height + 64f))
                        {
                            _headScreenOffset = new Vector2(screenPos.x - rootScreenX, screenPos.y - rootScreenY);
                            _headOffsetCaptured = true;
                        }
                    }
                }
                var blockImage = canvas.blockImage;
                if (blockImage != null && blockImage.Pointer != IntPtr.Zero)
                {
                    Sprite? bs = blockImage.sprite;
                    if (bs != null && bs.Pointer != IntPtr.Zero) _localBlockSprite = bs;
                }
                MelonLogger.Msg($"[CoopTeammateVisual] native canvas sprites heart={(_localHealthSprite != null)} block={(_localBlockSprite != null)} headOffsetCaptured={_headOffsetCaptured}");
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] capture EntityCanvas sprites failed: {ex.Message}");
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] CaptureNativeEntityCanvas failed: {ex.Message}");
        }
    }

    private static string[] BuildRelativePath(Transform root, Transform target)
    {
        if (root == null || target == null) return Array.Empty<string>();
        if (target == root) return new[] { root.name };
        var stack = new Stack<string>();
        Transform? cur = target;
        int guard = 0;
        while (cur != null && cur != root && guard++ < 32)
        {
            stack.Push(cur.name);
            cur = cur.parent;
        }
        if (cur != root) return Array.Empty<string>();
        return stack.ToArray();
    }

    private static List<PathSegment> CapturePathFromAncestor(Transform ancestor, Transform target)
    {
        var segments = new List<PathSegment>();
        if (ancestor == null || target == null) return segments;
        if (target == ancestor)
        {
            segments.Add(new PathSegment
            {
                Name = target.name,
                LocalPosition = target.localPosition,
                LocalRotation = target.localRotation,
                LocalScale = target.localScale,
            });
            return segments;
        }
        var chain = new List<Transform>();
        Transform? cur = target;
        int guard = 0;
        while (cur != null && cur != ancestor && guard++ < 32)
        {
            chain.Add(cur);
            cur = cur.parent;
        }
        if (cur != ancestor) return segments;
        chain.Reverse();
        foreach (Transform t in chain)
        {
            segments.Add(new PathSegment
            {
                Name = t.name,
                LocalPosition = t.localPosition,
                LocalRotation = t.localRotation,
                LocalScale = t.localScale,
            });
        }
        return segments;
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

        // 仅在槽位变化或尚未到位时移动本地玩家；到位后让原生受击/攻击位移动画自由发挥。
        Vector3 localTarget = ComputeSlotPosition(_localOrderIndex);
        try
        {
            Transform transform = localPlayer.transform;
            if (transform != null)
            {
                if (_localAppliedOrderIndex != _localOrderIndex)
                {
                    _localAppliedOrderIndex = _localOrderIndex;
                    _localReachedSlot = false;
                }
                if (!_localReachedSlot)
                {
                    Vector3 current = transform.position;
                    Vector3 next = Vector3.Lerp(current, localTarget, lerpT);
                    if ((localTarget - next).sqrMagnitude <= ReachedEpsilonSqr)
                    {
                        next = localTarget;
                        _localReachedSlot = true;
                    }
                    transform.position = next;
                }
            }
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
            if ((entry.TargetPos - entry.CurrentPos).sqrMagnitude <= ReachedEpsilonSqr)
                entry.CurrentPos = entry.TargetPos;
            try
            {
                if (entry.Go != null)
                {
                    entry.Go.transform.position = entry.CurrentPos + entry.VisualOffset;
                    entry.Go.transform.rotation = entry.BaseRotation;
                }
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
        (float ox, float oy) = CoopFormationRules.ComputeSlotOffset(orderIndex);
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

            RuntimeAnimatorController? controller = null;
            try
            {
                if (skin != null && skin.animatorController != null && skin.animatorController.Pointer != IntPtr.Zero)
                    controller = skin.animatorController;
            }
            catch { }

            AvatarEntry? entry = null;
            if (controller != null)
                entry = TryCreateClonedAvatar(player, controller, fallbackSprite);
            if (entry == null)
                entry = CreateManualAvatar(player, controller, fallbackSprite);

            if (entry != null)
            {
                AttachNativeHeadCanvas(entry);
                entry.TargetPos = ComputeSlotPosition(0);
                entry.CurrentPos = entry.TargetPos;
                try
                {
                    if (entry.Go != null)
                    {
                        entry.Go.transform.position = entry.CurrentPos + entry.VisualOffset;
                        entry.Go.transform.rotation = entry.BaseRotation;
                    }
                }
                catch { }
                MelonLogger.Msg($"[CoopTeammateVisual] created avatar P{player.PlayerId} char={player.CharacterName} mode={entry.RenderMode} clone={entry.CloneMode} sprite={(fallbackSprite != null)}");
                CoopDiagnosticsProbe.Record("ui", "avatar_clone", new
                {
                    player_id = player.PlayerId,
                    character = player.CharacterName,
                    render_mode = entry.RenderMode,
                    clone_mode = entry.CloneMode,
                    head_canvas_clone = entry.HeadCanvasClone,
                    head_heart_mode = entry.HeadHeartMode,
                });
            }
            return entry;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] CreateAvatar P{player.PlayerId} failed: {ex.Message}");
            return null;
        }
    }

    private AvatarEntry? TryCreateClonedAvatar(LobbyPlayerInfo player, RuntimeAnimatorController controller, Sprite? unlockableSprite)
    {
        if (_localVisualSourceGo == null || _localVisualSourceGo.Pointer == IntPtr.Zero)
        {
            MelonLogger.Msg("[CoopTeammateVisual] clone skipped: no visual source");
            return null;
        }
        GameObject? stage = null;
        GameObject? clone = null;
        try
        {
            stage = new GameObject("DitdCoop_AvatarCloneStage");
            stage.SetActive(false);

            clone = UnityEngine.Object.Instantiate<GameObject>(_localVisualSourceGo, stage.transform);
            if (clone == null || clone.Pointer == IntPtr.Zero)
            {
                MelonLogger.Msg("[CoopTeammateVisual] clone skipped: instantiate returned null");
                return null;
            }
            clone.SetActive(false);

            StripToPureVisual(clone);

            Animator? animator = FindFirstComponent<Animator>(clone);
            if (animator == null || animator.Pointer == IntPtr.Zero)
            {
                MelonLogger.Msg("[CoopTeammateVisual] clone fallback: no Animator after strip, using manual hierarchy");
                DestroyCloneStage(stage, clone);
                return null;
            }

            SpriteRenderer? primary = FindPrimaryRenderer(clone);
            if (primary == null || primary.Pointer == IntPtr.Zero)
            {
                MelonLogger.Msg($"[CoopTeammateVisual] clone skipped: no primary SpriteRenderer path={string.Join("/", _sourceSpritePath)}");
                DestroyCloneStage(stage, clone);
                return null;
            }
            MelonLogger.Msg($"[CoopTeammateVisual] clone primary renderer found {primary.gameObject.name} animator={animator.gameObject.name}");

            try
            {
                primary.sprite = null;
                primary.color = Color.white;
            }
            catch { }

            try
            {
                animator.runtimeAnimatorController = controller;
                animator.enabled = true;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] swap clone animator controller failed: {ex.Message}");
                DestroyCloneStage(stage, clone);
                return null;
            }

            clone.name = $"DitdCoop_TeammateAvatar_P{player.PlayerId}";
            try { clone.transform.SetParent(null, true); } catch { clone.transform.SetParent(null, false); }
            clone.transform.position = _localOriginPos + _visualSourceOffset;
            clone.transform.rotation = _visualSourceRotation;
            clone.transform.localScale = _visualSourceScale;
            clone.SetActive(true);

            try
            {
                animator.Rebind();
                animator.Update(0f);
                animator.Play(VisualEntity.AnimStateIdle, 0, 0f);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] start clone animator failed: {ex.Message}");
            }

            try { UnityEngine.Object.DestroyImmediate(stage); } catch { stage = null; }

            bool hasDamage = HasParameter(animator, VisualEntity.AnimParamDamage);
            bool hasDeath = HasParameter(animator, VisualEntity.AnimParamDeath);
            IntPtr unlockablePtr = IntPtr.Zero;
            try { if (unlockableSprite != null) unlockablePtr = unlockableSprite.Pointer; } catch { }

            return new AvatarEntry
            {
                PlayerId = player.PlayerId,
                CharacterName = player.CharacterName,
                PlayerName = player.Name,
                Go = clone,
                Renderer = primary,
                Animator = animator,
                RenderMode = "animator",
                CloneMode = true,
                UnlockableSpritePtr = unlockablePtr,
                VisualOffset = _visualSourceOffset,
                BaseRotation = _visualSourceRotation,
                BaseScale = _visualSourceScale,
                BreathPhase = (player.PlayerId * 1.37f) % 6.28f,
                HasDamageParam = hasDamage,
                HasDeathParam = hasDeath,
            };
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] clone avatar P{player.PlayerId} failed, trying manual hierarchy: {ex.Message}");
            try { DestroyCloneStage(stage, clone); } catch { }
            return null;
        }
    }

    private static void DestroyCloneStage(GameObject? stage, GameObject? clone)
    {
        try { if (clone != null && clone.Pointer != IntPtr.Zero) UnityEngine.Object.DestroyImmediate(clone); } catch { }
        try { if (stage != null && stage.Pointer != IntPtr.Zero) UnityEngine.Object.DestroyImmediate(stage); } catch { }
    }

    private static void StripToPureVisual(GameObject clone)
    {
        var removeGos = new HashSet<int>();
        var toDestroy = new List<Component>();
        try
        {
            var comps = clone.GetComponentsInChildren<Component>(true);
            if (comps != null)
            {
                for (int i = 0; i < comps.Length; i++)
                {
                    Component? comp = comps[i];
                    if (comp == null || comp.Pointer == IntPtr.Zero) continue;
                    // IL2CPP 组件数组的托管包装可能只暴露基类，必须用 TryCast 判断真实类型
                    Transform? transformComp = comp.TryCast<Transform>();
                    if (transformComp != null)
                    {
                        RectTransform? rectComp = comp.TryCast<RectTransform>();
                        if (rectComp != null && comp.gameObject != null && comp.gameObject != clone)
                            removeGos.Add(comp.gameObject.GetInstanceID());
                        continue;
                    }
                    Animator? animatorComp = comp.TryCast<Animator>();
                    SpriteRenderer? spriteComp = comp.TryCast<SpriteRenderer>();
                    SortingGroup? sortingGroupComp = comp.TryCast<SortingGroup>();
                    if (animatorComp != null || spriteComp != null || sortingGroupComp != null)
                        continue;

                    bool removeGo = false;
                    try
                    {
                        if (comp.TryCast<Graphic>() != null
                            || comp.TryCast<Canvas>() != null
                            || comp.TryCast<EntityCanvas>() != null
                            || comp.TryCast<VisualEntity>() != null)
                            removeGo = true;
                    }
                    catch { }
                    if (removeGo && comp.gameObject != null && comp.gameObject != clone)
                        removeGos.Add(comp.gameObject.GetInstanceID());
                    toDestroy.Add(comp);
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] gather clone components failed: {ex.Message}");
        }

        foreach (Component comp in toDestroy)
        {
            try
            {
                if (comp == null || comp.Pointer == IntPtr.Zero) continue;
                if (comp.TryCast<Transform>() != null) continue;
                UnityEngine.Object.DestroyImmediate(comp);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] strip component failed: {ex.Message}");
            }
        }

        if (removeGos.Count > 0)
        {
            try
            {
                var transforms = clone.GetComponentsInChildren<Transform>(true);
                if (transforms != null)
                {
                    for (int i = 0; i < transforms.Length; i++)
                    {
                        Transform? t = transforms[i];
                        if (t == null || t.Pointer == IntPtr.Zero) continue;
                        GameObject go = t.gameObject;
                        if (go == null || go == clone) continue;
                        if (!removeGos.Contains(go.GetInstanceID())) continue;
                        try
                        {
                            if (FindSpriteOrAnimator(go)) continue;
                            UnityEngine.Object.DestroyImmediate(go);
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] remove non-visual clone children failed: {ex.Message}");
            }
        }
    }

    private static bool FindSpriteOrAnimator(GameObject go)
    {
        try
        {
            var comps = go.GetComponentsInChildren<Component>(true);
            if (comps == null) return false;
            for (int i = 0; i < comps.Length; i++)
            {
                Component? c = comps[i];
                if (c == null || c.Pointer == IntPtr.Zero) continue;
                if (c.TryCast<SpriteRenderer>() != null || c.TryCast<Animator>() != null) return true;
            }
        }
        catch { }
        return false;
    }

    private static T? FindFirstComponent<T>(GameObject go) where T : Component
    {
        try
        {
            var comps = go.GetComponentsInChildren<Component>(true);
            if (comps == null) return null;
            for (int i = 0; i < comps.Length; i++)
            {
                Component? c = comps[i];
                if (c == null || c.Pointer == IntPtr.Zero) continue;
                T? typed = c.TryCast<T>();
                if (typed != null && typed.Pointer != IntPtr.Zero) return typed;
            }
        }
        catch { }
        return null;
    }

    private SpriteRenderer? FindPrimaryRenderer(GameObject clone)
    {
        if (clone == null) return null;
        try
        {
            if (_sourceSpritePath.Length == 1)
            {
                SpriteRenderer? rootRenderer = FindFirstComponent<SpriteRenderer>(clone);
                if (rootRenderer != null && rootRenderer.Pointer != IntPtr.Zero) return rootRenderer;
            }
            Transform? target = null;
            if (_sourceSpritePath.Length > 0)
            {
                Transform? cur = clone.transform;
                string[] path = _sourceSpritePath;
                int start = (_sourceSpritePath.Length == 1 && clone.name == path[0]) ? 1 : 0;
                for (int i = start; i < path.Length && cur != null; i++)
                    cur = FindDirectChild(cur, path[i]);
                target = cur;
            }
            if (target != null)
            {
                SpriteRenderer? r = FindFirstComponent<SpriteRenderer>(target.gameObject);
                if (r != null && r.Pointer != IntPtr.Zero) return r;
            }
        }
        catch { }
        try
        {
            SpriteRenderer? best = null;
            int bestOrder = int.MinValue;
            var comps = clone.GetComponentsInChildren<Component>(true);
            if (comps != null)
            {
                for (int i = 0; i < comps.Length; i++)
                {
                    Component? c = comps[i];
                    if (c == null || c.Pointer == IntPtr.Zero) continue;
                    SpriteRenderer? r = c.TryCast<SpriteRenderer>();
                    if (r == null || r.Pointer == IntPtr.Zero) continue;
                    string n = r.gameObject != null ? r.gameObject.name ?? string.Empty : string.Empty;
                    if (n.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (r.sortingOrder >= bestOrder)
                    {
                        bestOrder = r.sortingOrder;
                        best = r;
                    }
                }
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    private static Transform? FindDirectChild(Transform parent, string name)
    {
        if (parent == null || string.IsNullOrEmpty(name)) return null;
        try
        {
            int count = parent.childCount;
            for (int i = 0; i < count; i++)
            {
                Transform child = parent.GetChild(i);
                if (child != null && child.name == name) return child;
            }
        }
        catch { }
        return null;
    }

    private void AttachNativeHeadCanvas(AvatarEntry entry)
    {
        if (!HasNativeHeadCanvasSource)
        {
            entry.HeadCanvasClone = false;
            entry.HeadHeartMode = "fallback";
            return;
        }
        GameObject? stage = null;
        GameObject? clone = null;
        try
        {
            stage = new GameObject("DitdCoop_HeadCanvasStage");
            stage.SetActive(false);
            clone = UnityEngine.Object.Instantiate<GameObject>(_sourceEntityCanvasGo!, stage.transform);
            if (clone == null || clone.Pointer == IntPtr.Zero)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] P{entry.PlayerId} head canvas clone skipped: instantiate null");
                entry.HeadHeartMode = "fallback";
                return;
            }
            clone.SetActive(false);

            // 剥离前先采集全部引用与需隐藏/保留节点
            EntityCanvas? ec = FindFirstComponent<EntityCanvas>(clone);
            EntityHealth? eh = FindFirstComponent<EntityHealth>(clone);
            Image? healthImage = null;
            Image? blockImage = null;
            RectTransform? healthRootRt = null;
            RectTransform? blockRootRt = null;
            CustomText? healthCustom = null;
            CustomText? blockCustom = null;
            var hpTexts = new List<TMP_Text>();
            var blockTexts = new List<TMP_Text>();
            var liquidImages = new List<Image>();
            var hideGos = new List<GameObject>();

            try { healthImage = ec?.healthImage; } catch { }
            try { blockImage = ec?.blockImage; } catch { }
            try { healthRootRt = ec?.currentHealthDice; } catch { }
            try { blockRootRt = ec?.parentBlock; } catch { }
            try { healthCustom = ec?.healthText; } catch { }
            try { blockCustom = ec?.blockText; } catch { }

            if (healthImage == null || healthImage.Pointer == IntPtr.Zero)
            {
                try { healthImage = eh?.healthImage; } catch { }
            }
            if (healthRootRt == null || healthRootRt.Pointer == IntPtr.Zero)
            {
                try { healthRootRt = healthImage?.rectTransform?.parent as RectTransform; } catch { }
            }
            if (blockImage == null || blockImage.Pointer == IntPtr.Zero)
            {
                try
                {
                    GameObject? blockSearchRoot = blockRootRt != null && blockRootRt.Pointer != IntPtr.Zero
                        ? blockRootRt.gameObject
                        : clone;
                    Image[] allImgs = blockSearchRoot.GetComponentsInChildren<Image>(true);
                    if (allImgs != null)
                    {
                        foreach (Image im in allImgs)
                        {
                            if (im == null || im.Pointer == IntPtr.Zero) continue;
                            string gn = im.gameObject.name ?? string.Empty;
                            string sn = string.Empty;
                            try { if (im.sprite != null && im.sprite.Pointer != IntPtr.Zero) sn = im.sprite.name ?? string.Empty; } catch { }
                            if (gn == "Block Image" || sn == "Battle_UI_Shield_Value")
                            {
                                blockImage = im;
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            if (healthRootRt != null && healthRootRt.Pointer != IntPtr.Zero)
                CollectImages(healthRootRt.gameObject, liquidImages, fillOnly: false);
            try
            {
                string imgInfo = string.Empty;
                if (healthImage != null && healthImage.Pointer != IntPtr.Zero)
                    imgInfo += $"healthImage(type={healthImage.type},fill={healthImage.fillAmount},sprite={healthImage.sprite?.name},name={healthImage.gameObject.name}) ";
                imgInfo += $"ecCurrentHealthDice={(ec?.currentHealthDice != null ? ec.currentHealthDice.name : "null")} ecParentBlock={(ec?.parentBlock != null ? ec.parentBlock.name : "null")} ";
                if (healthRootRt != null && healthRootRt.Pointer != IntPtr.Zero)
                {
                    var imgs = healthRootRt.gameObject.GetComponentsInChildren<Image>(true);
                    imgInfo += $"rootImages={imgs?.Length ?? 0} ";
                    if (imgs != null)
                    {
                        foreach (Image im in imgs)
                        {
                            if (im == null) continue;
                            imgInfo += $"[{im.gameObject.name}:type={im.type}:fill={im.fillAmount}:sprite={im.sprite?.name}:color={im.color}]";
                        }
                    }
                    var all = healthRootRt.gameObject.GetComponentsInChildren<Component>(true);
                    if (all != null)
                    {
                        foreach (Component c in all)
                        {
                            if (c == null) continue;
                            if (c.TryCast<Mask>() != null || c.TryCast<RectMask2D>() != null)
                                imgInfo += $"[mask:{c.gameObject.name}:{c.GetType().Name}]";
                        }
                    }
                }
                var filledAll = clone.GetComponentsInChildren<Image>(true);
                if (filledAll != null)
                {
                    foreach (Image im in filledAll)
                    {
                        if (im == null) continue;
                        if (im.type != Image.Type.Simple)
                            imgInfo += $"[FILLED_GLOBAL:{im.gameObject.name}:type={im.type}:fill={im.fillAmount}]";
                    }
                }
                MelonLogger.Msg($"[CoopTeammateVisual] P{entry.PlayerId} head probe {imgInfo}");
            }
            catch (Exception ex) { MelonLogger.Warning($"[CoopTeammateVisual] head probe failed: {ex.Message}"); }
            if (healthImage != null && healthImage.Pointer != IntPtr.Zero)
                AddUniqueImage(liquidImages, healthImage);

            // 保存生命根下所有 Image 作为液面候选：原生 RefreshHealth 可能在受伤后动态切换 Filled 类型
            var fillImages = new List<Image>();
            foreach (Image img in liquidImages)
            {
                if (img == null || img.Pointer == IntPtr.Zero) continue;
                if (!fillImages.Any(i => i != null && i.Pointer == img.Pointer))
                    fillImages.Add(img);
            }
            if (healthImage != null)
            {
                bool already = fillImages.Any(i => i != null && i.Pointer == healthImage.Pointer);
                if (!already) fillImages.Add(healthImage);
            }

            if (healthCustom != null && healthCustom.Pointer != IntPtr.Zero)
                CollectCustomTextTmp(healthCustom, hpTexts);
            if (hpTexts.Count == 0 && eh?.healthTextGO != null && eh.healthTextGO.Pointer != IntPtr.Zero)
                CollectTmpTexts(eh.healthTextGO, hpTexts);
            if (healthRootRt != null && healthRootRt.Pointer != IntPtr.Zero && hpTexts.Count == 0)
                CollectTmpTexts(healthRootRt.gameObject, hpTexts);

            if (blockCustom != null && blockCustom.Pointer != IntPtr.Zero)
                CollectCustomTextTmp(blockCustom, blockTexts);
            if (blockRootRt != null && blockRootRt.Pointer != IntPtr.Zero)
                CollectTmpTexts(blockRootRt.gameObject, blockTexts);
            if (blockImage != null && blockImage.Pointer != IntPtr.Zero && blockTexts.Count == 0)
                CollectTmpTexts(blockImage.transform.parent != null ? blockImage.transform.parent.gameObject : blockImage.gameObject, blockTexts);

            void AddHide(GameObject? go)
            {
                if (go != null && go.Pointer != IntPtr.Zero && go != clone) hideGos.Add(go);
            }
            try { AddHide(ec?.parentParryRT?.gameObject); } catch { }
            try { AddHide(ec?.currentParryRT?.gameObject); } catch { }
            try { AddHide(ec?.modifiersParentRT?.gameObject); } catch { }
            try { AddHide(ec?.targetArrowPositionRT?.gameObject); } catch { }
            try { AddHide(ec?.attackMarker?.gameObject); } catch { }
            try { AddHide(ec?.blockMarker?.gameObject); } catch { }
            try { AddHide(ec?.healMarker?.gameObject); } catch { }
            try { AddHide(ec?.boostMarker?.gameObject); } catch { }
            try { AddHide(ec?.healthParticles?.gameObject); } catch { }
            try { AddHide(ec?.blockParticles?.gameObject); } catch { }
            try { AddHide(eh?.maxHealthText?.gameObject); } catch { }
            try { AddHide(eh?.healthHighlightImage?.gameObject); } catch { }

            // 运行期探测：若 healthText 下 TMP_Text 可直接写入数字渲染，则剥离 CustomText 零副作用；
            // 若原生数字完全依赖 CustomText 协调多层文本，则仅保留 healthText/blockText 两个 CustomText。
            bool directTmp = false;
            if (hpTexts.Count > 0)
            {
                try
                {
                    string probe = hpTexts[0] != null && !string.IsNullOrWhiteSpace(hpTexts[0].text) ? hpTexts[0].text : "0";
                    foreach (TMP_Text t in hpTexts)
                    {
                        if (t == null) continue;
                        t.text = probe;
                        t.ForceMeshUpdate();
                    }
                    directTmp = true;
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopTeammateVisual] P{entry.PlayerId} direct TMP probe failed: {ex.Message}");
                    directTmp = false;
                }
            }
            bool useCustomText = !directTmp && (healthCustom != null || blockCustom != null);
            var keepCustomPtrs = new HashSet<IntPtr>();
            if (useCustomText)
            {
                if (healthCustom != null && healthCustom.Pointer != IntPtr.Zero) keepCustomPtrs.Add(healthCustom.Pointer);
                if (blockCustom != null && blockCustom.Pointer != IntPtr.Zero) keepCustomPtrs.Add(blockCustom.Pointer);
            }

            StripHeadCanvasScripts(clone, keepCustomPtrs);
            foreach (GameObject go in hideGos)
            {
                try
                {
                    if (go != null && go.Pointer != IntPtr.Zero) go.SetActive(false);
                }
                catch { }
            }
            if (useCustomText)
            {
                try { if (healthCustom != null && healthCustom.Pointer != IntPtr.Zero) healthCustom.enabled = false; } catch { }
                try { if (blockCustom != null && blockCustom.Pointer != IntPtr.Zero) blockCustom.enabled = false; } catch { }
            }

            // 采集克隆后 Graphic 原始颜色，供倒地灰化后恢复
            var baseColors = new List<KeyValuePair<Graphic, Color>>();
            try
            {
                var graphics = clone.GetComponentsInChildren<Graphic>(true);
                if (graphics != null)
                {
                    foreach (Graphic g in graphics)
                    {
                        if (g == null || g.Pointer == IntPtr.Zero) continue;
                        baseColors.Add(new KeyValuePair<Graphic, Color>(g, g.color));
                    }
                }
            }
            catch { }

            // 配置克隆 Canvas 与排序
            Canvas? cloneCanvas = FindFirstComponent<Canvas>(clone);
            if (cloneCanvas != null && cloneCanvas.Pointer != IntPtr.Zero)
            {
                try
                {
                    if (_sourceHeadSortingLayerId != 0) cloneCanvas.sortingLayerID = _sourceHeadSortingLayerId;
                    cloneCanvas.sortingOrder = _sourceHeadSortingOrder;
                    if (_sourceHeadWorldCamera != null && _sourceHeadWorldCamera.Pointer != IntPtr.Zero)
                        cloneCanvas.worldCamera = _sourceHeadWorldCamera;
                }
                catch (Exception ex) { MelonLogger.Warning($"[CoopTeammateVisual] configure head canvas failed: {ex.Message}"); }
            }

            clone.name = $"DitdCoop_TeammateHeadCanvas_P{entry.PlayerId}";
            try { clone.transform.SetParent(null, true); } catch { clone.transform.SetParent(null, false); }
            clone.transform.position = _localOriginPos + _headCanvasOffset;
            clone.transform.rotation = _headCanvasRotation;
            clone.transform.localScale = _headCanvasScale;
            clone.SetActive(true);
            try { UnityEngine.Object.DestroyImmediate(stage); stage = null; } catch { }

            entry.HeadCanvasGo = clone;
            entry.HeadCanvasClone = true;
            entry.HeadHeartMode = "native_canvas";
            entry.HeadHeartImage = healthImage;
            entry.HeadHeartLiquidImages.AddRange(fillImages);
            entry.HeadBlockRoot = blockRootRt != null && blockRootRt.Pointer != IntPtr.Zero
                ? blockRootRt.gameObject
                : (blockImage != null && blockImage.Pointer != IntPtr.Zero ? blockImage.gameObject : null);
            entry.HeadBlockImage = blockImage;
            entry.HeadHpTexts.AddRange(hpTexts);
            entry.HeadBlockTexts.AddRange(blockTexts);
            entry.HeadHpCustomText = useCustomText ? healthCustom : null;
            entry.HeadBlockCustomText = useCustomText ? blockCustom : null;
            entry.HeadUseCustomText = useCustomText;
            entry.HeadBaseGraphicColors.AddRange(baseColors);
            entry.HeadAppliedHp = -1;
            entry.HeadAppliedMaxHp = -1;
            entry.HeadAppliedBlock = -1;
            entry.HeadAppliedDowned = null;
            entry.HeadAppliedHpText = string.Empty;
            entry.HeadAppliedBlockText = string.Empty;
            entry.HeadAppliedBlockVisible = null;
            MelonLogger.Msg($"[CoopTeammateVisual] P{entry.PlayerId} native head canvas cloned mode={(useCustomText ? "custom_text" : "direct_tmp")} hpTexts={hpTexts.Count} blockTexts={blockTexts.Count} liquid={fillImages.Count} blockRoot={entry.HeadBlockRoot != null}");
            CoopDiagnosticsProbe.Record("ui", "head_canvas_clone", new
            {
                player_id = entry.PlayerId,
                cloned = true,
                mode = "native_canvas",
                text_mode = useCustomText ? "custom_text" : "direct_tmp",
                hp_texts = hpTexts.Count,
                block_texts = blockTexts.Count,
                liquid_images = fillImages.Count,
            });
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] AttachNativeHeadCanvas P{entry.PlayerId} failed: {ex.Message}");
            entry.HeadCanvasClone = false;
            entry.HeadHeartMode = "fallback";
            try { DestroyCloneStage(stage, clone); } catch { }
            CoopDiagnosticsProbe.Record("ui", "head_canvas_clone", new { player_id = entry.PlayerId, cloned = false, error = ex.Message });
        }
    }

    private static void CollectImages(GameObject root, List<Image> target, bool fillOnly)
    {
        try
        {
            var images = root.GetComponentsInChildren<Image>(true);
            if (images == null) return;
            foreach (Image img in images)
            {
                if (img == null || img.Pointer == IntPtr.Zero) continue;
                if (fillOnly)
                {
                    try { if (img.type != Image.Type.Filled) continue; } catch { continue; }
                }
                AddUniqueImage(target, img);
            }
        }
        catch { }
    }

    private static void AddUniqueImage(List<Image> list, Image img)
    {
        if (img == null || img.Pointer == IntPtr.Zero) return;
        foreach (Image existing in list)
        {
            if (existing != null && existing.Pointer == img.Pointer) return;
        }
        list.Add(img);
    }

    private static void CollectCustomTextTmp(CustomText custom, List<TMP_Text> target)
    {
        if (custom == null || custom.Pointer == IntPtr.Zero) return;
        void AddTmp(TMP_Text? t)
        {
            if (t == null || t.Pointer == IntPtr.Zero) return;
            foreach (TMP_Text existing in target)
            {
                if (existing != null && existing.Pointer == t.Pointer) return;
            }
            target.Add(t);
        }
        try { AddTmp(custom.settingsText); } catch { }
        try { AddTmp(custom.charactersText); } catch { }
        try { AddTmp(custom.gradientText); } catch { }
        try { AddTmp(custom.outlineText); } catch { }
        try { AddTmp(custom.shadowText); } catch { }
        try
        {
            var all = custom.gameObject.GetComponentsInChildren<TMP_Text>(true);
            if (all != null)
            {
                foreach (TMP_Text t in all) AddTmp(t);
            }
        }
        catch { }
    }

    private static void CollectTmpTexts(GameObject root, List<TMP_Text> target)
    {
        if (root == null || root.Pointer == IntPtr.Zero) return;
        try
        {
            var all = root.GetComponentsInChildren<TMP_Text>(true);
            if (all == null) return;
            foreach (TMP_Text t in all)
            {
                if (t == null || t.Pointer == IntPtr.Zero) continue;
                bool exists = false;
                foreach (TMP_Text existing in target)
                {
                    if (existing != null && existing.Pointer == t.Pointer) { exists = true; break; }
                }
                if (!exists) target.Add(t);
            }
        }
        catch { }
    }

    private static void StripHeadCanvasScripts(GameObject clone, HashSet<IntPtr> keepCustomTextPtrs)
    {
        var toDestroy = new List<Component>();
        try
        {
            var comps = clone.GetComponentsInChildren<Component>(true);
            if (comps != null)
            {
                foreach (Component comp in comps)
                {
                    if (comp == null || comp.Pointer == IntPtr.Zero) continue;
                    if (comp.TryCast<Transform>() != null) continue;
                    if (comp.TryCast<Canvas>() != null) continue;
                    if (comp.TryCast<Graphic>() != null) continue;
                    if (comp.TryCast<CanvasGroup>() != null) continue;
                    if (comp.TryCast<CanvasScaler>() != null) continue;
                    if (comp.TryCast<UnityEngine.UI.BaseMeshEffect>() != null) continue;
                    if (comp.TryCast<CanvasRenderer>() != null) continue;
                    if (comp.TryCast<Animator>() != null) continue;

                    CustomText? custom = comp.TryCast<CustomText>();
                    if (custom != null && custom.Pointer != IntPtr.Zero && keepCustomTextPtrs.Contains(custom.Pointer))
                        continue;

                    bool blacklisted = custom != null
                        || comp.TryCast<EntityCanvas>() != null
                        || comp.TryCast<EntityHealth>() != null
                        || comp.TryCast<AttachedTooltip>() != null
                        || comp.TryCast<Tooltip>() != null
                        || comp.TryCast<Il2Cpp.Selectable>() != null
                        || comp.TryCast<UnityEngine.UI.Selectable>() != null
                        || comp.TryCast<Button>() != null
                        || comp.TryCast<GraphicRaycaster>() != null
                        || comp.TryCast<ParticleSystem>() != null
                        || comp.TryCast<Collider>() != null
                        || comp.TryCast<Collider2D>() != null;
                    if (blacklisted)
                    {
                        toDestroy.Add(comp);
                        continue;
                    }
                    // 其余非纯视觉 MonoBehaviour 一律剥离
                    if (comp.TryCast<MonoBehaviour>() != null)
                        toDestroy.Add(comp);
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] StripHeadCanvas gather failed: {ex.Message}");
        }
        foreach (Component comp in toDestroy)
        {
            try
            {
                if (comp != null && comp.Pointer != IntPtr.Zero)
                    UnityEngine.Object.DestroyImmediate(comp);
            }
            catch { }
        }
        try
        {
            var graphics = clone.GetComponentsInChildren<Graphic>(true);
            if (graphics != null)
            {
                foreach (Graphic g in graphics)
                {
                    if (g != null && g.Pointer != IntPtr.Zero) g.raycastTarget = false;
                }
            }
        }
        catch { }
    }

    private AvatarEntry? CreateManualAvatar(LobbyPlayerInfo player, RuntimeAnimatorController? controller, Sprite? fallbackSprite)
    {
        try
        {
            var go = new GameObject($"DitdCoop_TeammateAvatar_P{player.PlayerId}");
            Vector3 startPos = ComputeSlotPosition(0);
            bool animatorMode = controller != null;
            Vector3 offset = animatorMode ? _fallbackRootOffset : Vector3.zero;
            Quaternion baseRot = animatorMode ? _fallbackRootRotation : Quaternion.identity;
            Vector3 baseScale = animatorMode ? _fallbackRootScale : new Vector3(0.75f, 0.75f, 1f);
            go.transform.position = startPos + offset;
            go.transform.rotation = baseRot;
            go.transform.localScale = baseScale;

            SpriteRenderer? renderer = null;
            Animator? animator = null;
            if (animatorMode)
            {
                try
                {
                    animator = go.AddComponent<Animator>();
                    animator.runtimeAnimatorController = controller;
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopTeammateVisual] manual animator attach failed: {ex.Message}");
                    animator = null;
                    animatorMode = false;
                }
            }

            if (animatorMode)
            {
                Transform parent = go.transform;
                if (_fallbackSpritePath.Count > 0)
                {
                    for (int i = 0; i < _fallbackSpritePath.Count; i++)
                    {
                        PathSegment seg = _fallbackSpritePath[i];
                        var childGo = new GameObject(string.IsNullOrEmpty(seg.Name) ? "Sprite" : seg.Name);
                        childGo.transform.SetParent(parent, false);
                        childGo.transform.localPosition = seg.LocalPosition;
                        childGo.transform.localRotation = seg.LocalRotation;
                        childGo.transform.localScale = seg.LocalScale;
                        parent = childGo.transform;
                    }
                    renderer = parent.gameObject.AddComponent<SpriteRenderer>();
                }
                else
                {
                    var childGo = new GameObject("Sprite");
                    childGo.transform.SetParent(go.transform, false);
                    renderer = childGo.AddComponent<SpriteRenderer>();
                }
                try
                {
                    renderer.sprite = null;
                    renderer.color = Color.white;
                    if (_localSortingCached)
                    {
                        renderer.sortingLayerID = _localBaseSortingLayerId;
                        renderer.sortingOrder = _localBaseSortingOrder;
                    }
                    if (_localSharedMaterial != null && _localSharedMaterial.Pointer != IntPtr.Zero)
                        renderer.sharedMaterial = _localSharedMaterial;
                }
                catch { }
                try
                {
                    animator!.Rebind();
                    animator.Update(0f);
                    animator!.Play(VisualEntity.AnimStateIdle, 0, 0f);
                }
                catch (Exception ex) { MelonLogger.Warning($"[CoopTeammateVisual] manual animator start failed: {ex.Message}"); }
            }
            else
            {
                renderer = go.AddComponent<SpriteRenderer>();
                try
                {
                    if (fallbackSprite != null) renderer.sprite = fallbackSprite;
                    renderer.color = Color.white;
                    if (_localSortingCached)
                    {
                        renderer.sortingLayerID = _localBaseSortingLayerId;
                        renderer.sortingOrder = _localBaseSortingOrder;
                        if (_localSharedMaterial != null && _localSharedMaterial.Pointer != IntPtr.Zero)
                            renderer.sharedMaterial = _localSharedMaterial;
                    }
                    go.transform.localScale = new Vector3(0.75f, 0.75f, 1f);
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopTeammateVisual] configure manual sprite renderer failed: {ex.Message}");
                }
            }

            bool hasDamage = animator != null && HasParameter(animator, VisualEntity.AnimParamDamage);
            bool hasDeath = animator != null && HasParameter(animator, VisualEntity.AnimParamDeath);
            IntPtr unlockablePtr = IntPtr.Zero;
            try { if (fallbackSprite != null) unlockablePtr = fallbackSprite.Pointer; } catch { }

            return new AvatarEntry
            {
                PlayerId = player.PlayerId,
                CharacterName = player.CharacterName,
                PlayerName = player.Name,
                Go = go,
                Renderer = renderer,
                Animator = animator,
                RenderMode = animatorMode ? "animator" : "sprite_fallback",
                CloneMode = false,
                UnlockableSpritePtr = unlockablePtr,
                VisualOffset = offset,
                BaseRotation = baseRot,
                BaseScale = go.transform.localScale,
                BreathPhase = (player.PlayerId * 1.37f) % 6.28f,
                HasDamageParam = hasDamage,
                HasDeathParam = hasDeath,
            };
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopTeammateVisual] CreateManualAvatar P{player.PlayerId} failed: {ex.Message}");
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
        bool pointerDown = false;
        bool pointerHeld = false;
        bool pointerUp = false;
        try
        {
            pointerDown = Input.GetMouseButtonDown(0);
            pointerHeld = Input.GetMouseButton(0);
            pointerUp = Input.GetMouseButtonUp(0);
        }
        catch { }
        _giftTracker.Update(
            selectDice,
            hasSelected,
            handIndex,
            diceType,
            faceValue,
            _avatars.Count > 0,
            pointerDown,
            pointerHeld,
            pointerUp,
            Time.frameCount);
    }

    /// <summary>
    /// 返回本帧左键松手可赠出的手牌索引与骰子元数据：优先使用上一帧选中缓存，
    /// 其次回退当前仍选中态，供 BoardViewer / NativeHud 在同一帧做屏幕命中检测。
    /// </summary>
    public bool TryGetGiftReleaseHand(out int handIndex, out string diceType, out int faceValue)
    {
        return _giftTracker.TryGetReleaseHand(Time.frameCount, out handIndex, out diceType, out faceValue);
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
                entry.Go.transform.position = displayPos + entry.VisualOffset;
                UpdateHeadCanvas(entry, displayPos);

                Color color = Color.white;
                if (entry.IsDowned)
                    color = new Color(0.45f, 0.45f, 0.48f, 0.55f);
                else if (now < entry.DamageUntil)
                    color = new Color(1f, 0.45f, 0.45f, 1f);
                else if (now < entry.HighlightUntil)
                    color = Color.Lerp(Color.white, entry.HighlightColor, 0.55f);
                else if (_giftTracker.GiftHighlightActive)
                {
                    float pulse = 0.5f + 0.5f * (float)Math.Sin(now * 6.0);
                    Color giftTint = new Color(0.55f, 0.95f, 1f, 1f);
                    color = Color.Lerp(Color.white, giftTint, 0.25f + 0.2f * pulse);
                }
                entry.Renderer.color = color;

                Quaternion rotation = entry.IsDowned
                    ? entry.BaseRotation * Quaternion.Euler(0f, 0f, -18f)
                    : entry.BaseRotation;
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

                entry.FramesAlive++;
                if (entry.RenderMode == "animator" && !entry.SpriteDriven)
                {
                    Sprite? sp = entry.Renderer.sprite;
                    string spName = string.Empty;
                    try { spName = sp?.name ?? string.Empty; } catch { }
                    if (sp != null && sp.Pointer != IntPtr.Zero
                        && !string.Equals(spName, "empty", StringComparison.OrdinalIgnoreCase)
                        && (entry.UnlockableSpritePtr == IntPtr.Zero || sp.Pointer != entry.UnlockableSpritePtr))
                    {
                        entry.SpriteDriven = true;
                        MelonLogger.Msg($"[CoopTeammateVisual] P{entry.PlayerId} animator sprite driven: {sp.name} frames={entry.FramesAlive}");
                    }
                    else if (entry.FramesAlive >= 30 && !entry.SpriteMissingLogged)
                    {
                        entry.SpriteMissingLogged = true;
                        MelonLogger.Warning($"[CoopTeammateVisual] P{entry.PlayerId} animator sprite not driven after {entry.FramesAlive} frames (sprite={(sp != null ? sp.name : "null")})");
                    }
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] visual update P{entry.PlayerId} failed: {ex.Message}");
            }
        }
    }

    private void UpdateHeadCanvas(AvatarEntry entry, Vector3 displayPos)
    {
        if (!entry.HeadCanvasClone || entry.HeadCanvasGo == null || entry.HeadCanvasGo.Pointer == IntPtr.Zero) return;
        try
        {
            entry.HeadCanvasGo.transform.position = displayPos + _headCanvasOffset;
            entry.HeadCanvasGo.transform.rotation = _headCanvasRotation;
            entry.HeadCanvasGo.transform.localScale = _headCanvasScale;
        }
        catch { }

        int hp = entry.IsDowned ? 0 : Math.Max(0, entry.LastHp);
        int maxHp = Math.Max(0, entry.LastMaxHp);
        int block = Math.Max(0, entry.LastBlock);
        bool downed = entry.IsDowned;
        string hpText = hp.ToString();
        string blockText = block.ToString();
        bool showBlock = block > 0 && !downed;

        bool hpChanged = entry.HeadAppliedHp != hp
            || entry.HeadAppliedMaxHp != maxHp
            || entry.HeadAppliedDowned != downed
            || entry.HeadAppliedHpText != hpText;
        if (hpChanged)
        {
            entry.HeadAppliedHp = hp;
            entry.HeadAppliedMaxHp = maxHp;
            entry.HeadAppliedDowned = downed;
            entry.HeadAppliedHpText = hpText;
            float ratio = maxHp > 0 ? Mathf.Clamp01((float)hp / maxHp) : 0f;
            if (downed) ratio = 0f;
            foreach (Image fill in entry.HeadHeartLiquidImages)
            {
                try
                {
                    if (fill == null || fill.Pointer == IntPtr.Zero) continue;
                    if (fill.type == Image.Type.Filled)
                        fill.fillAmount = ratio;
                }
                catch { }
            }
            ApplyHeadTexts(entry.HeadUseCustomText, entry.HeadHpCustomText, entry.HeadHpTexts, hpText);
            ApplyHeadGraphicTint(entry, downed);
        }

        bool blockChanged = entry.HeadAppliedBlock != block
            || entry.HeadAppliedDowned != downed
            || entry.HeadAppliedBlockVisible != showBlock
            || entry.HeadAppliedBlockText != blockText;
        if (blockChanged)
        {
            entry.HeadAppliedBlock = block;
            entry.HeadAppliedBlockVisible = showBlock;
            entry.HeadAppliedBlockText = blockText;
            try
            {
                if (entry.HeadBlockRoot != null && entry.HeadBlockRoot.Pointer != IntPtr.Zero)
                {
                    if (showBlock)
                    {
                        // 克隆时本地蓝盾处于隐藏态，原生隐藏动画会把父节点缩放为 0；显示前恢复单位缩放。
                        Vector3 sc = entry.HeadBlockRoot.transform.localScale;
                        if (Mathf.Abs(sc.x) < 0.001f || Mathf.Abs(sc.y) < 0.001f)
                            entry.HeadBlockRoot.transform.localScale = Vector3.one;
                    }
                    entry.HeadBlockRoot.SetActive(showBlock);
                }
            }
            catch { }
            try
            {
                if (entry.HeadBlockImage != null && entry.HeadBlockImage.Pointer != IntPtr.Zero)
                {
                    if (showBlock)
                    {
                        Vector3 isc = entry.HeadBlockImage.transform.localScale;
                        if (Mathf.Abs(isc.x) < 0.001f || Mathf.Abs(isc.y) < 0.001f)
                            entry.HeadBlockImage.transform.localScale = Vector3.one;
                    }
                    entry.HeadBlockImage.gameObject.SetActive(showBlock);
                }
            }
            catch { }
            try
            {
                bool actuallyVisible = showBlock
                    && entry.HeadBlockRoot != null && entry.HeadBlockRoot.Pointer != IntPtr.Zero
                    && entry.HeadBlockRoot.activeInHierarchy
                    && entry.HeadBlockImage != null && entry.HeadBlockImage.Pointer != IntPtr.Zero
                    && entry.HeadBlockImage.enabled && entry.HeadBlockImage.gameObject.activeInHierarchy;
                entry.HeadAppliedBlockVisible = actuallyVisible;
            }
            catch { entry.HeadAppliedBlockVisible = false; }
            if (showBlock)
                ApplyHeadTexts(entry.HeadUseCustomText, entry.HeadBlockCustomText, entry.HeadBlockTexts, blockText);
        }
    }

    private static void ApplyHeadTexts(bool useCustomText, CustomText? custom, List<TMP_Text> texts, string value)
    {
        if (useCustomText && custom != null && custom.Pointer != IntPtr.Zero)
        {
            try
            {
                custom.SetTextNoParse(value);
                custom.ForceMeshUpdate();
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopTeammateVisual] CustomText SetTextNoParse failed: {ex.Message}");
            }
        }
        foreach (TMP_Text t in texts)
        {
            try
            {
                if (t == null || t.Pointer == IntPtr.Zero) continue;
                if (!useCustomText && t.text != value) t.text = value;
                t.ForceMeshUpdate();
            }
            catch { }
        }
    }

    private static void ApplyHeadGraphicTint(AvatarEntry entry, bool downed)
    {
        foreach (KeyValuePair<Graphic, Color> pair in entry.HeadBaseGraphicColors)
        {
            try
            {
                Graphic g = pair.Key;
                if (g == null || g.Pointer == IntPtr.Zero) continue;
                if (downed)
                {
                    Color baseColor = pair.Value;
                    g.color = new Color(baseColor.r * 0.55f, baseColor.g * 0.55f, baseColor.b * 0.62f, baseColor.a * 0.72f);
                }
                else
                {
                    g.color = pair.Value;
                }
            }
            catch { }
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
        try
        {
            if (entry.HeadCanvasGo != null && entry.HeadCanvasGo.Pointer != IntPtr.Zero)
                UnityEngine.Object.Destroy(entry.HeadCanvasGo);
        }
        catch { }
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
        _localVisualSourceGo = null;
        _localHealthSprite = null;
        _localBlockSprite = null;
        _sourceEntityCanvasGo = null;
        _hasNativeHeadSource = false;
        _headCanvasOffset = Vector3.zero;
        _headCanvasRotation = Quaternion.identity;
        _headCanvasScale = Vector3.one;
        _sourceHeadSortingLayerId = 0;
        _sourceHeadSortingOrder = 0;
        _sourceHeadWorldCamera = null;
        _fallbackSprite = null;
        _fallbackSpritePath = new List<PathSegment>();
        _localSharedMaterial = null;
        _sourceSpritePath = Array.Empty<string>();
        _headScreenOffset = new Vector2(0f, 120f);
        _headOffsetCaptured = false;
        _giftTracker.Reset();
        _localOrderIndex = 0;
        _localAppliedOrderIndex = -1;
        _localReachedSlot = false;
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
