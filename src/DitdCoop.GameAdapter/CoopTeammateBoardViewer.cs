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
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace DitdCoop.GameAdapter;

/// <summary>
/// 只读「查看队友棋盘」覆盖视图：直接把原生棋盘外观还原到本地棋盘位置，用原生格位与 VisualDice
/// 展示队友实时棋盘与手牌；选骰赠送时支持直接点击空位精准投放，绝不修改本地棋盘真实状态。
/// </summary>
public sealed class CoopTeammateBoardViewer : System.IDisposable
{
    private const float FallbackRootWidth = 380f;
    private const float FallbackRootHeight = 340f;
    private const float HandAreaWidth = 360f;
    private const float HandAreaHeight = 52f;

    private readonly CoopRuntimeController _controller;
    private readonly Func<TMP_FontAsset?> _fontProvider;

    private GameObject? _canvasGo;
    private Canvas? _canvas;
    private RectTransform? _root;
    private Image? _boardBg;
    private RectTransform? _slotLayer;
    private RectTransform? _handArea;
    private TMP_Text? _handLabel;
    private TMP_Text? _titleText;
    private TMP_Text? _energyText;
    private TMP_Text? _backText;
    private TMP_Text? _emptyHint;
    private GameObject? _headerGo;
    private sealed class SlotHit
    {
        public int PlayerId;
        public int X;
        public int Y;
        public RectTransform? Rt;
    }

    private readonly List<GameObject> _slotWidgets = new();
    private readonly List<GameObject> _handDiceWidgets = new();
    private readonly List<SlotHit> _slotHits = new();
    private readonly List<Graphic> _hiddenLocalGraphics = new();
    // 查看器覆盖层会盖住游戏自带鼠标光标（CursorVisual 在独立/同级 Canvas），临时把光标提到查看器上方。
    private Canvas? _cursorOverrideCanvas;
    private bool _cursorCanvasCreated;
    private bool _cursorOverrideSortingOriginal;
    private int _cursorSortingOrderOriginal;

    private bool _built;
    private bool _disposed;
    private bool _open;
    private bool _localBoardHidden;
    private IntPtr _hiddenBoardPtr = IntPtr.Zero;
    private int _nativeDiceCount;
    private int _fallbackDiceCount;
    private int _playerId;
    private string _renderKey = string.Empty;
    private string _visualMode = "fallback_tile";
    private string _spriteResolution = "none";
    private int _slotCount;
    private int _diceCount;
    private int _handCount;
    private bool _lastGiftSelectable;
    private long _lastBoardStatusEventMs;
    private float _viewerFaceRatio;
    private float _sourceFaceBodyRatio;
    private float _appliedRefPpu = -1f;
    private bool _diceScaleDiagLogged;

    public CoopTeammateBoardViewer(CoopRuntimeController controller, Func<TMP_FontAsset?> fontProvider)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _fontProvider = fontProvider ?? throw new ArgumentNullException(nameof(fontProvider));
    }

    public bool IsOpen => _open;
    public int PlayerId => _playerId;
    public int SlotCount => _slotCount;
    public int DiceCount => _diceCount;
    public int HandCount => _handCount;
    public string VisualMode => _visualMode;
    public string SpriteResolution => _spriteResolution;
    public int NativeDiceCount => _nativeDiceCount;
    public int FallbackDiceCount => _fallbackDiceCount;
    public float FaceRatio => _viewerFaceRatio;

    public bool ToggleForPlayer(int playerId)
    {
        if (_open && _playerId == playerId)
        {
            Close();
            return false;
        }
        OpenFor(playerId);
        return _open;
    }

    public bool SetOpen(bool open, int? playerId = null)
    {
        int target = playerId ?? (_playerId > 0 ? _playerId : ResolveDefaultTeammate());
        if (!open) { Close(); return false; }
        if (target <= 0) return false;
        OpenFor(target);
        return _open;
    }

    private void ResetViewerStats()
    {
        _viewerFaceRatio = 0f;
        _slotCount = 0;
        _diceCount = 0;
        _handCount = 0;
        _nativeDiceCount = 0;
        _fallbackDiceCount = 0;
        _visualMode = "fallback_tile";
        _renderKey = string.Empty;
    }

    public void Close()
    {
        if (!_open)
        {
            RestoreLocalBoardVisuals();
            return;
        }
        _open = false;
        ResetViewerStats();
        try { if (_root != null) _root.gameObject.SetActive(false); } catch { }
        RestoreGameCursorSorting();
        RestoreLocalBoardVisuals();
        CoopDiagnosticsProbe.Record("ui", "teammate_board_toggle", new { open = false, player_id = _playerId });
    }

    public void OpenFor(int playerId)
    {
        if (playerId <= 0) return;
        bool changed = !_open || _playerId != playerId;
        _open = true;
        _playerId = playerId;
        if (changed)
            _renderKey = string.Empty;
        if (changed)
            CoopDiagnosticsProbe.Record("ui", "teammate_board_toggle", new { open = true, player_id = playerId });
    }

    private int ResolveDefaultTeammate()
    {
        CoopSession? session = _controller.Session;
        if (session == null) return 0;
        int localId = session.LocalPlayerId.Value;
        foreach (int id in session.Teammates.Keys.OrderBy(k => k))
        {
            if (id != localId) return id;
        }
        return 0;
    }

    public void Update(CoopSession? session)
    {
        if (_disposed) return;
        try
        {
            if (session == null || session.State != CoopSessionState.InBattle)
            {
                if (_open) Close();
                else RestoreLocalBoardVisuals();
                if (_root != null && _root.gameObject.activeSelf) _root.gameObject.SetActive(false);
                if (_headerGo != null && _headerGo.activeSelf) _headerGo.SetActive(false);
                if (_handArea != null && _handArea.gameObject.activeSelf) _handArea.gameObject.SetActive(false);
                return;
            }

            HandleHotkeys(session);

            if (!_open)
            {
                RestoreLocalBoardVisuals();
                if (_root != null && _root.gameObject.activeSelf) _root.gameObject.SetActive(false);
                if (_headerGo != null && _headerGo.activeSelf) _headerGo.SetActive(false);
                if (_handArea != null && _handArea.gameObject.activeSelf) _handArea.gameObject.SetActive(false);
                return;
            }

            if (!EnsureBuilt()) return;
            if (_root == null) return;

            if (_playerId <= 0) _playerId = ResolveDefaultTeammate();
            if (_playerId <= 0 || !session.Teammates.TryGetValue(_playerId, out TeammateStatusMessage? status) || status == null)
            {
                status = null;
            }
            var players = session.LobbyState?.Players;
            string charName = "Cinder";
            if (players != null)
            {
                foreach (LobbyPlayerInfo p in players)
                {
                    if (p.PlayerId == _playerId) { charName = p.CharacterName; break; }
                }
            }
            CoopHudLanguage lang = _controller.NativeHud.ResolvedLanguage;
            RefreshChrome(session, status, charName, lang);

            bool giftSelectable = IsGiftSelectionActive();
            string key = BuildRenderKey(status, lang, charName, giftSelectable);
            if (key != _renderKey)
            {
                _renderKey = key;
                try
                {
                    RebuildContent(session, status, lang, giftSelectable);
                }
                finally
                {
                    HideLocalBoardVisuals();
                }
            }
            else if (_lastGiftSelectable != giftSelectable)
            {
                _lastGiftSelectable = giftSelectable;
                _renderKey = string.Empty;
            }
            else
            {
                HideLocalBoardVisuals();
            }

            if (_controller.BattleAdapter?.IsInSelectDicePhase() == true)
                TryHandleGiftDragRelease();
        }
        catch (Exception ex)
        {
            long now = Environment.TickCount64;
            if (now - _lastBoardStatusEventMs > 2000)
            {
                _lastBoardStatusEventMs = now;
                MelonLogger.Warning($"[CoopBoardViewer] Update failed: {ex.Message}");
                CoopDiagnosticsProbe.Record("ui", "board_viewer_error", new { error = ex.Message });
            }
        }
    }

    private void HandleHotkeys(CoopSession session)
    {
        try
        {
            if (_open && Input.GetKeyDown(KeyCode.Escape))
            {
                Close();
                return;
            }
            if (!Input.GetKeyDown(KeyCode.Tab)) return;
            if (_open)
            {
                Close();
                return;
            }
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null || bs.CurrentTurnState != BattleSystem.TurnState.SelectDice) return;
            if (IsInputFieldFocused()) return;
            int target = ResolveDefaultTeammate();
            if (target > 0) OpenFor(target);
        }
        catch { }
    }

    private static bool IsInputFieldFocused()
    {
        try
        {
            GameObject? selected = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            if (selected == null || selected.Pointer == IntPtr.Zero) return false;
            var comps = selected.GetComponents<Component>();
            if (comps != null)
            {
                foreach (Component c in comps)
                {
                    if (c == null) continue;
                    string name = c.GetType().Name ?? string.Empty;
                    if (name.IndexOf("InputField", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
        }
        catch { }
        return false;
    }

    private bool IsGiftSelectionActive()
    {
        try
        {
            if (_controller.BattleAdapter == null || !_controller.BattleAdapter.IsInSelectDicePhase()) return false;
            CoopTeammateVisualManager visual = _controller.TeammateVisual;
            return visual.GiftHighlightActive && visual.SelectedGiftHandIndex >= 0;
        }
        catch { return false; }
    }

    private bool EnsureBuilt()
    {
        if (_built) return true;
        TMP_FontAsset? font = _fontProvider();
        if (font == null || font.Pointer == IntPtr.Zero) return false;
        try
        {
            _canvasGo = new GameObject("DitdCoop_TeammateBoardViewerCanvas");
            try { UnityEngine.Object.DontDestroyOnLoad(_canvasGo); } catch { }
            _canvas = _canvasGo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 80;
            CanvasScaler scaler = _canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.matchWidthOrHeight = 0.5f;
            _canvasGo.AddComponent<GraphicRaycaster>();

            // 原生棋盘覆盖层：直接贴在本地棋盘的原生屏幕矩形上，不再使用自绘面板边框。
            var rootGo = new GameObject("NativeBoardRoot");
            rootGo.transform.SetParent(_canvasGo.transform, false);
            _root = rootGo.AddComponent<RectTransform>();
            _root.anchorMin = new Vector2(0.5f, 0.5f);
            _root.anchorMax = new Vector2(0.5f, 0.5f);
            _root.pivot = new Vector2(0.5f, 0.5f);
            _root.sizeDelta = new Vector2(FallbackRootWidth, FallbackRootHeight);
            _boardBg = rootGo.AddComponent<Image>();
            _boardBg.color = Color.white;
            _boardBg.raycastTarget = true;
            _boardBg.preserveAspect = false;

            var slotLayerGo = new GameObject("SlotLayer");
            slotLayerGo.transform.SetParent(rootGo.transform, false);
            _slotLayer = EnsureRect(slotLayerGo);
            _slotLayer.anchorMin = Vector2.zero;
            _slotLayer.anchorMax = Vector2.one;
            _slotLayer.offsetMin = Vector2.zero;
            _slotLayer.offsetMax = Vector2.zero;

            var headerGo = new GameObject("ViewerHeader");
            headerGo.transform.SetParent(_canvasGo.transform, false);
            _headerGo = headerGo;
            RectTransform headerRt = EnsureRect(headerGo);
            headerRt.anchorMin = new Vector2(0.5f, 1f);
            headerRt.anchorMax = new Vector2(0.5f, 1f);
            headerRt.pivot = new Vector2(0.5f, 1f);
            headerRt.anchoredPosition = new Vector2(0f, -86f);
            headerRt.sizeDelta = new Vector2(560f, 28f);

            Color viewerLabelBg = new Color(0.14f, 0.10f, 0.07f, 0.82f);
            Color viewerLabelGold = new Color(0.62f, 0.46f, 0.19f, 0.92f);

            var titleBgGo = new GameObject("TitleBg");
            titleBgGo.transform.SetParent(headerGo.transform, false);
            RectTransform titleBgRt = EnsureRect(titleBgGo);
            titleBgRt.anchorMin = new Vector2(0f, 0.5f);
            titleBgRt.anchorMax = new Vector2(0f, 0.5f);
            titleBgRt.pivot = new Vector2(0f, 0.5f);
            titleBgRt.anchoredPosition = Vector2.zero;
            titleBgRt.sizeDelta = new Vector2(360f, 24f);
            Image titleBg = titleBgGo.AddComponent<Image>();
            titleBg.color = viewerLabelBg;
            titleBg.raycastTarget = false;
            AddBorder(titleBgGo.transform, viewerLabelGold, 1f);
            _titleText = CreateText("Title", titleBgGo.transform, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, 12f, new Color(0.99f, 0.91f, 0.67f, 1f), TextAlignmentOptions.MidlineLeft);
            _titleText.rectTransform.offsetMin = new Vector2(8f, 0f);
            _titleText.rectTransform.offsetMax = new Vector2(-8f, 0f);
            ApplyOutline(_titleText, new Color32(18, 12, 8, 250), 0.28f);

            var energyBgGo = new GameObject("EnergyBg");
            energyBgGo.transform.SetParent(headerGo.transform, false);
            RectTransform energyBgRt = EnsureRect(energyBgGo);
            energyBgRt.anchorMin = new Vector2(1f, 0.5f);
            energyBgRt.anchorMax = new Vector2(1f, 0.5f);
            energyBgRt.pivot = new Vector2(1f, 0.5f);
            energyBgRt.anchoredPosition = new Vector2(-82f, 0f);
            energyBgRt.sizeDelta = new Vector2(48f, 24f);
            Image energyBg = energyBgGo.AddComponent<Image>();
            energyBg.color = viewerLabelBg;
            energyBg.raycastTarget = false;
            AddBorder(energyBgGo.transform, viewerLabelGold, 1f);
            _energyText = CreateText("Energy", energyBgGo.transform, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, 12f, new Color(0.72f, 0.96f, 1f, 1f), TextAlignmentOptions.Center);
            _energyText.rectTransform.offsetMin = new Vector2(2f, 0f);
            _energyText.rectTransform.offsetMax = new Vector2(-2f, 0f);
            ApplyOutline(_energyText, new Color32(18, 12, 8, 250), 0.28f);

            var backGo = new GameObject("BackButton");
            backGo.transform.SetParent(headerGo.transform, false);
            RectTransform backRt = EnsureRect(backGo);
            backRt.anchorMin = new Vector2(1f, 0.5f);
            backRt.anchorMax = new Vector2(1f, 0.5f);
            backRt.pivot = new Vector2(1f, 0.5f);
            backRt.anchoredPosition = new Vector2(0f, 0f);
            backRt.sizeDelta = new Vector2(76f, 24f);
            Image backImg = backGo.AddComponent<Image>();
            backImg.color = new Color(0.14f, 0.10f, 0.07f, 0.86f);
            backImg.raycastTarget = true;
            AddBorder(backGo.transform, viewerLabelGold, 1f);
            Button backButton = backGo.AddComponent<Button>();
            backButton.targetGraphic = backImg;
            backButton.onClick.AddListener((UnityEngine.Events.UnityAction)(() => Close()));
            _backText = CreateText("BackText", backGo.transform, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, 10.5f, new Color(0.99f, 0.91f, 0.69f, 1f), TextAlignmentOptions.Center);
            _backText.rectTransform.offsetMin = Vector2.zero;
            _backText.rectTransform.offsetMax = Vector2.zero;
            ApplyOutline(_backText, new Color32(18, 12, 8, 250), 0.28f);

            var handGo = new GameObject("TeammateHand");
            handGo.transform.SetParent(_canvasGo.transform, false);
            _handArea = EnsureRect(handGo);
            _handArea.anchorMin = new Vector2(1f, 1f);
            _handArea.anchorMax = new Vector2(1f, 1f);
            _handArea.pivot = new Vector2(1f, 1f);
            _handArea.anchoredPosition = new Vector2(-18f, -142f);
            _handArea.sizeDelta = new Vector2(HandAreaWidth, HandAreaHeight);
            var handLabelBgGo = new GameObject("HandLabelBg");
            handLabelBgGo.transform.SetParent(handGo.transform, false);
            RectTransform handLabelBgRt = EnsureRect(handLabelBgGo);
            handLabelBgRt.anchorMin = new Vector2(0f, 0.5f);
            handLabelBgRt.anchorMax = new Vector2(0f, 0.5f);
            handLabelBgRt.pivot = new Vector2(0f, 0.5f);
            handLabelBgRt.anchoredPosition = new Vector2(2f, 0f);
            handLabelBgRt.sizeDelta = new Vector2(84f, 20f);
            Image handLabelBg = handLabelBgGo.AddComponent<Image>();
            handLabelBg.color = viewerLabelBg;
            handLabelBg.raycastTarget = false;
            AddBorder(handLabelBgGo.transform, viewerLabelGold, 1f);
            _handLabel = CreateText("HandLabel", handLabelBgGo.transform, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, 11f, new Color(0.99f, 0.93f, 0.77f, 1f), TextAlignmentOptions.MidlineLeft);
            _handLabel.rectTransform.offsetMin = new Vector2(6f, 0f);
            _handLabel.rectTransform.offsetMax = new Vector2(-6f, 0f);
            ApplyOutline(_handLabel, new Color32(18, 12, 8, 250), 0.28f);

            _emptyHint = CreateText("Hint", headerGo.transform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, -22f), 10.5f, new Color(0.7f, 0.98f, 1f, 1f), TextAlignmentOptions.Center);
            _emptyHint.rectTransform.sizeDelta = new Vector2(520f, 18f);
            ApplyOutline(_emptyHint, new Color32(18, 12, 10, 245), 0.26f);
            _emptyHint.gameObject.SetActive(false);

            _root.gameObject.SetActive(false);
            _headerGo.SetActive(false);
            _handArea.gameObject.SetActive(false);
            _built = true;
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBoardViewer] EnsureBuilt failed: {ex.Message}");
            DisposeUi();
            return false;
        }
    }

    private void EnsureGameCursorAboveViewer()
    {
        if (_canvas == null) return;
        try
        {
            if (_cursorOverrideCanvas != null && _cursorOverrideCanvas.Pointer != IntPtr.Zero)
            {
                if (_cursorOverrideCanvas.sortingOrder <= _canvas.sortingOrder)
                    _cursorOverrideCanvas.sortingOrder = _canvas.sortingOrder + 10;
                return;
            }
            CursorVisual? cursor = UnityEngine.Object.FindObjectOfType<CursorVisual>();
            if (cursor == null || cursor.Pointer == IntPtr.Zero) return;
            Canvas? existing = cursor.GetComponent<Canvas>();
            if (existing != null && existing.Pointer != IntPtr.Zero)
            {
                _cursorOverrideCanvas = existing;
                _cursorCanvasCreated = false;
                _cursorOverrideSortingOriginal = existing.overrideSorting;
                _cursorSortingOrderOriginal = existing.sortingOrder;
                existing.overrideSorting = true;
                existing.sortingOrder = _canvas.sortingOrder + 10;
            }
            else
            {
                Canvas created = cursor.gameObject.AddComponent<Canvas>();
                created.overrideSorting = true;
                created.sortingOrder = _canvas.sortingOrder + 10;
                _cursorOverrideCanvas = created;
                _cursorCanvasCreated = true;
            }
        }
        catch { }
    }

    private void RestoreGameCursorSorting()
    {
        try
        {
            if (_cursorOverrideCanvas != null && _cursorOverrideCanvas.Pointer != IntPtr.Zero)
            {
                if (_cursorCanvasCreated)
                {
                    UnityEngine.Object.Destroy(_cursorOverrideCanvas);
                }
                else
                {
                    _cursorOverrideCanvas.overrideSorting = _cursorOverrideSortingOriginal;
                    _cursorOverrideCanvas.sortingOrder = _cursorSortingOrderOriginal;
                }
            }
        }
        catch { }
        _cursorOverrideCanvas = null;
        _cursorCanvasCreated = false;
    }

    private void RefreshChrome(CoopSession session, TeammateStatusMessage? status, string charName, CoopHudLanguage lang)
    {
        if (_root == null) return;
        if (!_root.gameObject.activeSelf) _root.gameObject.SetActive(true);
        if (_headerGo != null && !_headerGo.activeSelf) _headerGo.SetActive(true);
        if (_handArea != null && !_handArea.gameObject.activeSelf) _handArea.gameObject.SetActive(true);
        EnsureGameCursorAboveViewer();

        float scale = _canvas != null && _canvas.scaleFactor > 0f ? _canvas.scaleFactor : 1f;
        float rootW = FallbackRootWidth;
        float rootH = FallbackRootHeight;
        if (status != null && status.BoardViewportWidth > 0.01f && status.BoardViewportHeight > 0.01f)
        {
            rootW = status.BoardViewportWidth * Screen.width / scale;
            rootH = status.BoardViewportHeight * Screen.height / scale;
            if (rootW < 120f || rootH < 120f)
            {
                rootW = FallbackRootWidth;
                rootH = FallbackRootHeight;
            }
        }
        _root.sizeDelta = new Vector2(rootW, rootH);
        float centerScreenX = Screen.width * 0.5f;
        float centerScreenY = Screen.height * 0.5f + 24f * scale;
        if (TryGetNativeBoardScreenRect(out float minX, out float minY, out float maxX, out float maxY))
        {
            centerScreenX = (minX + maxX) * 0.5f;
            centerScreenY = (minY + maxY) * 0.5f;
        }
        float cx = centerScreenX / scale;
        float cy = centerScreenY / scale;
        float screenCx = Screen.width / scale * 0.5f;
        float screenCy = Screen.height / scale * 0.5f;
        _root.anchoredPosition = new Vector2(cx - screenCx, cy - screenCy);

        if (_handArea != null)
            _handArea.sizeDelta = new Vector2(HandAreaWidth, HandAreaHeight);

        if (_titleText != null)
            _titleText.text = CoopHudStrings.TeammateBoardTitle(_playerId, charName, lang);
        if (_energyText != null)
            _energyText.text = $"E:{status?.Energy ?? 0}";
        if (_backText != null)
            _backText.text = CoopHudStrings.TeammateBoardBackShort(lang);
        if (_handLabel != null)
            _handLabel.text = $"{CoopHudStrings.TeammateBoardHandLabel(lang)} ({status?.HandDice?.Count ?? 0})";
    }

    private static string BuildRenderKey(TeammateStatusMessage? status, CoopHudLanguage lang, string charName, bool giftSelectable)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append((int)lang).Append('|').Append(charName).Append('|').Append(giftSelectable ? '1' : '0').Append('|');
        sb.Append(status?.Energy ?? -1).Append('|').Append(status?.BoardVisualName ?? string.Empty).Append('|');
        if (status?.BoardSlots != null)
        {
            foreach (BoardSlotSyncDto s in status.BoardSlots)
            {
                sb.Append(s.X).Append(',').Append(s.Y).Append(',').Append(s.Active ? 1 : 0).Append(',')
                  .Append(s.Locked ? 1 : 0).Append(',').Append(s.Occupied ? 1 : 0).Append(',')
                  .Append(s.FaceIndex).Append(',').Append(s.FaceValue).Append(',').Append(s.EffectiveValue).Append(',')
                  .Append(s.FromPlayerId).Append(',').Append(s.DiceType).Append(',').Append(s.CompressedDice).Append(',')
                  .Append(s.HasVisualPos ? 1 : 0).Append(',').Append(s.VisualX).Append(',').Append(s.VisualY).Append(';');
            }
        }
        sb.Append('|');
        if (status?.HandDice != null)
        {
            foreach (HandDiceSyncDto h in status.HandDice)
            {
                sb.Append(h.HandIndex).Append(',').Append(h.FaceValue).Append(',').Append(h.FaceIndex).Append(',')
                  .Append(h.DiceType).Append(',').Append(h.CompressedDice).Append(';');
            }
        }
        return sb.ToString();
    }

    private void ClearContent()
    {
        foreach (GameObject go in _slotWidgets) { try { if (go != null) { go.SetActive(false); UnityEngine.Object.Destroy(go); } } catch { } }
        _slotWidgets.Clear();
        foreach (GameObject go in _handDiceWidgets) { try { if (go != null) { go.SetActive(false); UnityEngine.Object.Destroy(go); } } catch { } }
        _handDiceWidgets.Clear();
        _slotHits.Clear();
    }

    private void RebuildContent(CoopSession session, TeammateStatusMessage? status, CoopHudLanguage lang, bool giftSelectable)
    {
        if (_slotLayer == null || _handArea == null) return;
        RestoreLocalBoardVisuals();
        ClearContent();
        List<BoardSlotSyncDto> slots = status?.BoardSlots ?? new List<BoardSlotSyncDto>();
        List<HandDiceSyncDto> hand = status?.HandDice ?? new List<HandDiceSyncDto>();
        _slotCount = slots.Count;
        _diceCount = slots.Count(s => s != null && s.Occupied);
        _handCount = hand.Count;
        _lastGiftSelectable = giftSelectable;
        _nativeDiceCount = 0;
        _fallbackDiceCount = 0;

        BattleBoard? localBoard = SafeGameApi.FindBattleBoard();
        GameObject? localVisualSource = FindLocalVisualDiceSourceGo();
        _viewerFaceRatio = float.MaxValue;
        _sourceFaceBodyRatio = 0f;
        SyncViewerScalerFromSource(localVisualSource);
        bool haveTemplate = TryGetLocalSlotTemplate(localBoard, out GameObject? templateGo, out float slotScreenW, out float slotScreenH, out string templateSpriteName);
        if (slotScreenW < 4f) slotScreenW = 54f;
        if (slotScreenH < 4f) slotScreenH = 54f;

        Sprite? localBoardSprite = null;
        try
        {
            if (localBoard != null && localBoard.boardImage != null && localBoard.boardImage.Pointer != IntPtr.Zero)
            {
                Sprite s = localBoard.boardImage.sprite;
                if (s != null && s.Pointer != IntPtr.Zero) localBoardSprite = s;
            }
        }
        catch { }
        Sprite? boardSprite = ResolveBoardSprite(status?.BoardVisualName, localBoardSprite, out string spriteSource);
        _spriteResolution = spriteSource;
        if (_boardBg != null)
        {
            if (boardSprite != null && boardSprite.Pointer != IntPtr.Zero)
            {
                _boardBg.sprite = boardSprite;
                _boardBg.color = Color.white;
                _boardBg.preserveAspect = true;
            }
            else
            {
                _boardBg.sprite = null;
                _boardBg.color = new Color(0.36f, 0.24f, 0.14f, 0.95f);
            }
        }

        float rootW = _root != null && _root.rect.width > 80f ? _root.rect.width : FallbackRootWidth;
        float rootH = _root != null && _root.rect.height > 80f ? _root.rect.height : FallbackRootHeight;
        float canvasScale = _canvas != null && _canvas.scaleFactor > 0f ? _canvas.scaleFactor : 1f;
        float boardScreenW = rootW * canvasScale;
        float boardScreenH = rootH * canvasScale;
        int minX = 0, maxX = 0, minY = 0, maxY = 0;
        bool haveBounds = false;
        foreach (BoardSlotSyncDto s in slots)
        {
            if (s == null || !s.Active) continue;
            if (!haveBounds) { minX = maxX = s.X; minY = maxY = s.Y; haveBounds = true; }
            else
            {
                if (s.X < minX) minX = s.X;
                if (s.X > maxX) maxX = s.X;
                if (s.Y < minY) minY = s.Y;
                if (s.Y > maxY) maxY = s.Y;
            }
        }
        int cols = Math.Max(1, maxX - minX + 1);
        int rows = Math.Max(1, maxY - minY + 1);
        bool anyNativeSlot = false;

        foreach (BoardSlotSyncDto s in slots)
        {
            if (s == null || !s.Active) continue;
            float nx;
            float ny;
            if (s.HasVisualPos)
            {
                nx = s.VisualX;
                ny = s.VisualY;
            }
            else
            {
                float fx = cols <= 1 ? 0.5f : (s.X - minX) / (float)(cols - 1);
                float fy = rows <= 1 ? 0.5f : (s.Y - minY) / (float)(rows - 1);
                nx = 0.16f + fx * 0.68f;
                ny = 0.16f + fy * 0.68f;
            }
            float px = (nx - 0.5f) * rootW;
            float py = (ny - 0.5f) * rootH;

            float slotTargetW = s.VisualWidth > 0.01f ? s.VisualWidth * boardScreenW : slotScreenW;
            float slotTargetH = s.VisualHeight > 0.01f ? s.VisualHeight * boardScreenH : slotScreenH;
            if (slotTargetW < 8f) slotTargetW = Mathf.Min(64f, boardScreenW * 0.14f);
            if (slotTargetH < 8f) slotTargetH = Mathf.Min(64f, boardScreenH * 0.14f);

            GameObject? slotGo = null;
            if (templateGo != null)
            {
                slotGo = TryBuildNativeSlot(templateGo, templateSpriteName, _slotLayer, slotTargetW, slotTargetH);
                if (slotGo != null) anyNativeSlot = true;
            }
            if (slotGo == null)
            {
                slotGo = BuildFallbackSlot(s, px, py, slotTargetW / canvasScale, slotTargetH / canvasScale);
            }
            else
            {
                RectTransform srt = EnsureRect(slotGo);
                srt.anchorMin = new Vector2(0.5f, 0.5f);
                srt.anchorMax = new Vector2(0.5f, 0.5f);
                srt.pivot = new Vector2(0.5f, 0.5f);
                srt.anchoredPosition = new Vector2(px, py);
            }
            if (slotGo == null) continue;

            if (s.Locked)
            {
                try
                {
                    foreach (Image img in slotGo.GetComponentsInChildren<Image>(true))
                    {
                        if (img == null || img.Pointer == IntPtr.Zero) continue;
                        Color c = img.color;
                        img.color = new Color(c.r * 0.62f, c.g * 0.62f, c.b * 0.62f, Mathf.Min(1f, c.a + 0.15f));
                    }
                }
                catch { }
            }

            if (!s.Occupied && !s.Locked)
            {
                _slotHits.Add(new SlotHit
                {
                    PlayerId = _playerId,
                    X = s.X,
                    Y = s.Y,
                    Rt = EnsureRect(slotGo),
                });
            }

            bool clickable = giftSelectable && !s.Occupied && !s.Locked;
            if (clickable)
            {
                Image? hit = null;
                try
                {
                    foreach (Image img in slotGo.GetComponentsInChildren<Image>(true))
                    {
                        if (img != null && img.Pointer != IntPtr.Zero) { hit = img; break; }
                    }
                }
                catch { }
                if (hit == null)
                {
                    var hitGo = new GameObject("SlotHit");
                    hitGo.transform.SetParent(slotGo.transform, false);
                    RectTransform hrt = EnsureRect(hitGo);
                    hrt.anchorMin = Vector2.zero;
                    hrt.anchorMax = Vector2.one;
                    hrt.offsetMin = Vector2.zero;
                    hrt.offsetMax = Vector2.zero;
                    hit = hitGo.AddComponent<Image>();
                    hit.color = new Color(0f, 0f, 0f, 0.001f);
                }
                hit.raycastTarget = true;
                Button btn = slotGo.AddComponent<Button>();
                btn.targetGraphic = hit;
                int capturedX = s.X;
                int capturedY = s.Y;
                int capturedPlayer = _playerId;
                btn.onClick.AddListener((UnityEngine.Events.UnityAction)(() => OnSlotClicked(capturedPlayer, capturedX, capturedY)));
                AddBorder(slotGo.transform, new Color(0.38f, 0.95f, 1f, 0.95f), 2f);
            }

            if (s.Occupied)
            {
                GameObject? dieGo = null;
                if (localVisualSource != null)
                {
                    dieGo = TryBuildNativeDice(localVisualSource, slotGo.transform, s.CompressedDice, s.FaceIndex, s.FaceValue, true, slotTargetW * 0.82f);
                }
                if (dieGo != null)
                {
                    _nativeDiceCount++;
                }
                else
                {
                    _fallbackDiceCount++;
                    BuildFallbackDie(slotGo.transform, s.DiceType, s.FaceValue, s.Properties, slotTargetW * 0.72f / canvasScale);
                }
            }

            if (s.FromPlayerId > 0)
            {
                var tagGo = new GameObject("FromTag");
                tagGo.transform.SetParent(slotGo.transform, false);
                RectTransform trt = EnsureRect(tagGo);
                trt.anchorMin = new Vector2(1f, 1f);
                trt.anchorMax = new Vector2(1f, 1f);
                trt.pivot = new Vector2(1f, 1f);
                trt.anchoredPosition = new Vector2(4f, 4f);
                trt.sizeDelta = new Vector2(24f, 12f);
                Image tagBg = tagGo.AddComponent<Image>();
                tagBg.color = new Color(0.12f, 0.35f, 0.38f, 0.95f);
                tagBg.raycastTarget = false;
                TMP_Text tagText = CreateStretchText("Text", tagGo.transform, 8f, new Color(0.85f, 1f, 1f, 1f), TextAlignmentOptions.Center);
                tagText.text = $"P{s.FromPlayerId}";
            }
            _slotWidgets.Add(slotGo);
        }

        // 队友手牌：原生骰子悬浮在右上角，避免遮盖本地手牌托盘。
        float spacing = hand.Count <= 0 ? 46f : Mathf.Min(46f, 250f / Math.Max(1, hand.Count));
        float startX = 88f + spacing * 0.5f;
        for (int i = 0; i < hand.Count; i++)
        {
            HandDiceSyncDto h = hand[i];
            if (h == null) continue;
            GameObject? dieGo = null;
            if (localVisualSource != null)
                dieGo = TryBuildNativeDice(localVisualSource, _handArea, h.CompressedDice, h.FaceIndex, h.FaceValue, false, 46f);
            if (dieGo != null)
            {
                RectTransform drt = dieGo.GetComponent<RectTransform>();
                if (drt != null)
                {
                    drt.anchorMin = new Vector2(0f, 0.5f);
                    drt.anchorMax = new Vector2(0f, 0.5f);
                    drt.pivot = new Vector2(0.5f, 0.5f);
                    drt.anchoredPosition = new Vector2(startX + i * spacing, 0f);
                }
                _nativeDiceCount++;
                _handDiceWidgets.Add(dieGo);
            }
            else
            {
                _fallbackDiceCount++;
                GameObject tile = BuildFallbackDie(_handArea, h.DiceType, h.FaceValue, h.Properties, 36f);
                RectTransform trt = EnsureRect(tile);
                trt.anchorMin = new Vector2(0f, 0.5f);
                trt.anchorMax = new Vector2(0f, 0.5f);
                trt.pivot = new Vector2(0.5f, 0.5f);
                trt.anchoredPosition = new Vector2(startX + i * spacing, 0f);
                _handDiceWidgets.Add(tile);
            }
        }

        if (_emptyHint != null)
        {
            if (slots.Count == 0)
            {
                _emptyHint.gameObject.SetActive(true);
                _emptyHint.text = CoopHudStrings.TeammateBoardWaiting(lang);
            }
            else if (giftSelectable)
            {
                _emptyHint.gameObject.SetActive(true);
                _emptyHint.text = CoopHudStrings.TeammateBoardEmptyHint(lang);
            }
            else
            {
                _emptyHint.gameObject.SetActive(false);
            }
        }

        if (_viewerFaceRatio == float.MaxValue || _viewerFaceRatio <= 0f)
            _viewerFaceRatio = 0f;
        bool expectsDice = _diceCount > 0 || hand.Count > 0;
        _visualMode = (!expectsDice && anyNativeSlot)
            || (anyNativeSlot && _nativeDiceCount > 0 && _fallbackDiceCount == 0)
            ? "native_visual_dice"
            : "fallback_tile";
        CoopDiagnosticsProbe.Record("ui", "teammate_board_render", new
        {
            player_id = _playerId,
            slots = _slotCount,
            dice = _diceCount,
            hand = _handCount,
            visual_mode = _visualMode,
            sprite_source = _spriteResolution,
            board_visual = status?.BoardVisualName ?? string.Empty,
            face_ratio = Math.Round(_viewerFaceRatio, 3),
            source_face_ratio = Math.Round(_sourceFaceBodyRatio, 3),
        });
    }

    private GameObject? BuildFallbackSlot(BoardSlotSyncDto s, float px, float py, float slotW, float slotH)
    {
        var slotGo = new GameObject($"FallbackSlot_{s.X}_{s.Y}");
        slotGo.transform.SetParent(_slotLayer, false);
        RectTransform srt = EnsureRect(slotGo);
        srt.anchorMin = new Vector2(0.5f, 0.5f);
        srt.anchorMax = new Vector2(0.5f, 0.5f);
        srt.pivot = new Vector2(0.5f, 0.5f);
        srt.sizeDelta = new Vector2(slotW, slotH);
        srt.anchoredPosition = new Vector2(px, py);
        Image slotImg = slotGo.AddComponent<Image>();
        slotImg.color = s.Locked ? new Color(0.15f, 0.13f, 0.12f, 0.92f) : new Color(0.3f, 0.2f, 0.12f, 0.92f);
        slotImg.raycastTarget = false;
        return slotGo;
    }

    private void OnSlotClicked(int playerId, int x, int y)
    {
        try
        {
            CoopTeammateVisualManager visual = _controller.TeammateVisual;
            if (!visual.GiftHighlightActive || visual.SelectedGiftHandIndex < 0) return;
            int handIndex = visual.SelectedGiftHandIndex;
            string diceType = visual.SelectedDiceType;
            int faceValue = visual.SelectedFaceValue;
            TriggerGiftToSlot(playerId, x, y, handIndex, diceType, faceValue, out _);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBoardViewer] OnSlotClicked failed: {ex.Message}");
        }
    }

    private bool TriggerGiftToSlot(int playerId, int x, int y, int handIndex, string diceType, int faceValue, out string message)
    {
        CoopHudLanguage lang = _controller.NativeHud.ResolvedLanguage;
        bool ok = _controller.TryGiftDiceToSlotFromUi(handIndex, playerId, x, y, out message);
        if (ok)
        {
            SafeGameApi.ClearSelectedHandDice();
            _controller.ShowToast(CoopHudStrings.GiftToSlotToast(diceType, faceValue, playerId, x, y, lang), true);
            _renderKey = string.Empty;
        }
        else if (!string.Equals(message, "duplicate_suppressed", StringComparison.Ordinal))
        {
            _controller.ShowToast(CoopHudStrings.GiftFailedToast(message, lang), false);
        }
        return ok;
    }

    private void TryHandleGiftDragRelease()
    {
        try
        {
            CoopTeammateVisualManager visual = _controller.TeammateVisual;
            if (!visual.TryGetGiftReleaseHand(out int handIndex, out string diceType, out int faceValue)) return;
            Vector2 mouse = Input.mousePosition;
            if (TryHandleGiftReleaseAt(mouse, handIndex, diceType, faceValue, out int targetId, out int slotX, out int slotY, out _))
            {
                CoopDiagnosticsProbe.Record("gift", "ui_drag_release", new
                {
                    flow = "board_viewer",
                    hand_index = handIndex,
                    to_player_id = targetId,
                    slot_x = slotX,
                    slot_y = slotY,
                    ok = true,
                });
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBoardViewer] TryHandleGiftDragRelease failed: {ex.Message}");
        }
    }

    /// <summary>按屏幕坐标命中查看器中的队友可用空位并触发赠骰，供拖拽松手与自动化验收共用。</summary>
    public bool TryHandleGiftReleaseAt(Vector2 screenPoint, int handIndex, string diceType, int faceValue, out int targetPlayerId, out int targetX, out int targetY, out string message)
    {
        targetPlayerId = 0;
        targetX = -1;
        targetY = -1;
        message = "no_slot_hit";
        if (!_open) { message = "board_viewer_closed"; return false; }
        try
        {
            if (_controller.BattleAdapter == null || !_controller.BattleAdapter.IsInSelectDicePhase())
            {
                message = "not_select_dice_phase";
                return false;
            }
            if (_controller.IsPointerOverOverlayPanel(screenPoint))
            {
                message = "over_overlay_panel";
                return false;
            }
            foreach (SlotHit hit in _slotHits)
            {
                RectTransform? rt = hit.Rt;
                if (rt == null || rt.Pointer == IntPtr.Zero) continue;
                if (!RectTransformUtility.RectangleContainsScreenPoint(rt, screenPoint, null)) continue;
                targetPlayerId = hit.PlayerId;
                targetX = hit.X;
                targetY = hit.Y;
                message = string.Empty;
                return TriggerGiftToSlot(hit.PlayerId, hit.X, hit.Y, handIndex, diceType, faceValue, out message);
            }
            return false;
        }
        catch (Exception ex)
        {
            message = $"hit_test_failed: {ex.Message}";
            MelonLogger.Warning($"[CoopBoardViewer] TryHandleGiftReleaseAt failed: {ex.Message}");
            return false;
        }
    }

    public List<Dictionary<string, object?>> BuildSlotHitScreenRects()
    {
        var list = new List<Dictionary<string, object?>>();
        try
        {
            foreach (SlotHit hit in _slotHits)
            {
                RectTransform? rt = hit.Rt;
                if (rt == null || rt.Pointer == IntPtr.Zero) continue;
                Rect rect = rt.rect;
                Vector3 world = rt.TransformPoint(new Vector3(rect.center.x, rect.center.y, 0f));
                Vector2 screen = RectTransformUtility.WorldToScreenPoint(null, world);
                list.Add(new Dictionary<string, object?>
                {
                    ["player_id"] = hit.PlayerId,
                    ["slot_x"] = hit.X,
                    ["slot_y"] = hit.Y,
                    ["screen_x"] = Math.Round(screen.x, 1),
                    ["screen_y"] = Math.Round(screen.y, 1),
                    ["width"] = Math.Round(rect.width * Math.Abs(rt.lossyScale.x), 1),
                    ["height"] = Math.Round(rect.height * Math.Abs(rt.lossyScale.y), 1),
                });
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBoardViewer] BuildSlotHitScreenRects failed: {ex.Message}");
        }
        return list;
    }

    private static bool TryGetLocalSlotTemplate(BattleBoard? board, out GameObject? templateGo, out float slotW, out float slotH, out string slotSpriteName)
    {
        templateGo = null;
        slotW = 54f;
        slotH = 54f;
        slotSpriteName = string.Empty;
        try
        {
            if (board == null) return false;
            var slots = board.boardSlots;
            if (slots == null) return false;
            for (int i = 0; i < slots.Count; i++)
            {
                BoardSlot slot = slots[i];
                if (slot == null || slot.Pointer == IntPtr.Zero) continue;
                GameObject? go = null;
                try { go = slot.gameObject; } catch { }
                if (go == null || go.Pointer == IntPtr.Zero) continue;
                if (!go.activeInHierarchy) continue;
                bool measured = false;
                try
                {
                    Image? slotImage = slot.slotImage;
                    if (slotImage != null && slotImage.Pointer != IntPtr.Zero && slotImage.transform != null)
                    {
                        try
                        {
                            Sprite sp = slotImage.sprite;
                            if (sp != null && sp.Pointer != IntPtr.Zero) slotSpriteName = sp.name ?? string.Empty;
                        }
                        catch { }
                        RectTransform? irt = slotImage.transform.TryCast<RectTransform>();
                        if (irt != null && MeasureScreenRect(irt, out float iminX, out float iminY, out float imaxX, out float imaxY))
                        {
                            float iw = imaxX - iminX;
                            float ih = imaxY - iminY;
                            if (iw > 8f && ih > 8f)
                            {
                                slotW = iw;
                                slotH = ih;
                                measured = true;
                            }
                        }
                    }
                }
                catch { }
                if (!measured)
                {
                    if (MeasureGraphicsScreenRect(go.transform, out float minX, out float minY, out float maxX, out float maxY))
                    {
                        float w = maxX - minX;
                        float h = maxY - minY;
                        if (w > 8f && h > 8f)
                        {
                            slotW = w;
                            slotH = h;
                        }
                    }
                }
                templateGo = go;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static bool TryGetNativeBoardScreenRect(out float minX, out float minY, out float maxX, out float maxY)
    {
        minX = minY = maxX = maxY = 0f;
        try
        {
            BattleBoard? board = SafeGameApi.FindBattleBoard();
            if (board == null) return false;
            Image? boardImage = board.boardImage;
            if (boardImage == null || boardImage.Pointer == IntPtr.Zero) return false;
            RectTransform? rt = boardImage.transform != null ? boardImage.transform.TryCast<RectTransform>() : null;
            if (rt == null) return false;
            return MeasureScreenRect(rt, out minX, out minY, out maxX, out maxY);
        }
        catch { return false; }
    }

    private static Sprite? ResolveBoardSprite(string? visualName, Sprite? localSprite, out string source)
    {
        source = "none";
        string wanted = visualName ?? string.Empty;
        if (localSprite != null && localSprite.Pointer != IntPtr.Zero)
        {
            string localName = localSprite.name ?? string.Empty;
            if (string.IsNullOrEmpty(wanted) || string.Equals(localName, wanted, StringComparison.Ordinal))
            {
                source = string.IsNullOrEmpty(wanted) ? "local" : "local_exact";
                return localSprite;
            }
        }
        if (!string.IsNullOrEmpty(wanted))
        {
            try
            {
                Sprite[] all = Resources.FindObjectsOfTypeAll<Sprite>();
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        Sprite s = all[i];
                        if (s == null || s.Pointer == IntPtr.Zero) continue;
                        string name = s.name ?? string.Empty;
                        if (string.Equals(name, wanted, StringComparison.Ordinal))
                        {
                            source = "loaded_exact";
                            return s;
                        }
                    }
                    for (int i = 0; i < all.Length; i++)
                    {
                        Sprite s = all[i];
                        if (s == null || s.Pointer == IntPtr.Zero) continue;
                        string name = s.name ?? string.Empty;
                        if (name.EndsWith(wanted, StringComparison.Ordinal) || wanted.EndsWith(name, StringComparison.Ordinal))
                        {
                            source = "loaded_suffix";
                            return s;
                        }
                    }
                }
            }
            catch { }
        }
        if (localSprite != null && localSprite.Pointer != IntPtr.Zero)
        {
            source = "local_fallback";
            return localSprite;
        }
        return null;
    }

    private void HideLocalBoardVisuals()
    {
        try
        {
            BattleBoard? board = SafeGameApi.FindBattleBoard();
            if (board == null || board.gameObject == null || board.gameObject.Pointer == IntPtr.Zero)
                return;
            IntPtr boardPtr = board.gameObject.Pointer;
            if (_localBoardHidden && _hiddenBoardPtr == boardPtr)
            {
                // 打开期间本地仍可能新落子，增量隐藏新出现的棋盘骰子 Graphic。
                CollectBoardDiceGraphics();
                return;
            }
            if (_localBoardHidden && _hiddenBoardPtr != boardPtr)
                RestoreLocalBoardVisuals();
            CollectAndDisableGraphics(board.gameObject.transform);
            CollectBoardDiceGraphics();
            _hiddenBoardPtr = boardPtr;
            _localBoardHidden = true;
        }
        catch { }
    }

    private void CollectBoardDiceGraphics()
    {
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return;
            GameObjectDice[] boardDice = dm.GetAllPlayerGODicesOnBoard();
            if (boardDice == null) return;
            for (int i = 0; i < boardDice.Length; i++)
            {
                GameObjectDice d = boardDice[i];
                if (d == null || d.Pointer == IntPtr.Zero) continue;
                try
                {
                    if (d.gameObject != null && d.gameObject.Pointer != IntPtr.Zero)
                        CollectAndDisableGraphics(d.gameObject.transform);
                }
                catch { }
            }
        }
        catch { }
    }

    private void CollectAndDisableGraphics(Transform root)
    {
        if (root == null) return;
        try
        {
            Graphic[] graphics = root.GetComponentsInChildren<Graphic>(true);
            if (graphics == null) return;
            foreach (Graphic g in graphics)
            {
                if (g == null || g.Pointer == IntPtr.Zero) continue;
                try
                {
                    if (!g.enabled) continue;
                    g.enabled = false;
                    _hiddenLocalGraphics.Add(g);
                }
                catch { }
            }
        }
        catch { }
    }

    private void RestoreLocalBoardVisuals()
    {
        if (!_localBoardHidden && _hiddenLocalGraphics.Count == 0) return;
        _localBoardHidden = false;
        _hiddenBoardPtr = IntPtr.Zero;
        foreach (Graphic g in _hiddenLocalGraphics)
        {
            try
            {
                if (g != null && g.Pointer != IntPtr.Zero) g.enabled = true;
            }
            catch { }
        }
        _hiddenLocalGraphics.Clear();
    }

    private static GameObject? TryBuildNativeSlot(GameObject sourceSlotGo, string sourceSpriteName, Transform parent, float targetScreenW, float targetScreenH)
    {
        if (sourceSlotGo == null || sourceSlotGo.Pointer == IntPtr.Zero) return null;
        GameObject? stage = null;
        GameObject? wrapper = null;
        GameObject? clone = null;
        try
        {
            stage = new GameObject("DitdCoop_ViewerSlotStage");
            stage.SetActive(false);
            clone = UnityEngine.Object.Instantiate<GameObject>(sourceSlotGo, stage.transform);
            if (clone == null || clone.Pointer == IntPtr.Zero) return null;
            clone.SetActive(false);

            // 去掉格位上的本地骰子与业务脚本，只保留原生视觉节点。
            try
            {
                VisualDice[] vds = clone.GetComponentsInChildren<VisualDice>(true);
                if (vds != null)
                {
                    foreach (VisualDice vd in vds)
                    {
                        if (vd == null || vd.Pointer == IntPtr.Zero) continue;
                        GameObject? vgo = null;
                        try { vgo = vd.gameObject; } catch { }
                        if (vgo != null && vgo.Pointer != clone.Pointer)
                            UnityEngine.Object.DestroyImmediate(vgo);
                    }
                }
            }
            catch { }
            try
            {
                GameObjectDice[] gds = clone.GetComponentsInChildren<GameObjectDice>(true);
                if (gds != null)
                {
                    foreach (GameObjectDice gd in gds)
                    {
                        if (gd == null || gd.Pointer == IntPtr.Zero) continue;
                        GameObject? ggo = null;
                        try { ggo = gd.gameObject; } catch { }
                        if (ggo != null && ggo.Pointer != clone.Pointer)
                            UnityEngine.Object.DestroyImmediate(ggo);
                    }
                }
            }
            catch { }
            StripSlotScripts(clone);

            wrapper = new GameObject("ViewerSlot");
            wrapper.transform.SetParent(parent, false);
            RectTransform wrt = EnsureRect(wrapper);
            wrt.anchorMin = new Vector2(0.5f, 0.5f);
            wrt.anchorMax = new Vector2(0.5f, 0.5f);
            wrt.pivot = new Vector2(0.5f, 0.5f);
            float canvasScale = 1f;
            try
            {
                RectTransform prt = EnsureRect(parent.gameObject);
                Canvas? canvas = prt.GetComponentInParent<Canvas>();
                if (canvas != null && canvas.scaleFactor > 0f) canvasScale = canvas.scaleFactor;
            }
            catch { }
            wrt.sizeDelta = new Vector2(targetScreenW / canvasScale, targetScreenH / canvasScale);
            wrt.localScale = Vector3.one;

            try { clone.transform.SetParent(wrapper.transform, false); } catch { clone.transform.SetParent(wrapper.transform, true); }
            RectTransform? crt = clone.GetComponent<RectTransform>();
            if (crt != null)
            {
                crt.anchorMin = new Vector2(0.5f, 0.5f);
                crt.anchorMax = new Vector2(0.5f, 0.5f);
                crt.pivot = new Vector2(0.5f, 0.5f);
                crt.anchoredPosition = Vector2.zero;
            }
            wrapper.SetActive(true);
            clone.SetActive(true);
            NormalizeSlotSize(clone, wrapper, targetScreenW, targetScreenH, canvasScale, sourceSpriteName);
            try { UnityEngine.Object.DestroyImmediate(stage); stage = null; } catch { }
            return wrapper;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBoardViewer] TryBuildNativeSlot failed: {ex.Message}");
            try { DestroyStage(stage, clone); } catch { }
            try { if (wrapper != null && wrapper.Pointer != IntPtr.Zero) UnityEngine.Object.DestroyImmediate(wrapper); } catch { }
            return null;
        }
    }

    private static void NormalizeSlotSize(GameObject clone, GameObject wrapper, float targetScreenW, float targetScreenH, float canvasScale, string sourceSpriteName)
    {
        try
        {
            RectTransform? targetRt = null;
            try
            {
                Image[] images = clone.GetComponentsInChildren<Image>(true);
                if (images != null)
                {
                    for (int i = 0; i < images.Length; i++)
                    {
                        Image im = images[i];
                        if (im == null || im.Pointer == IntPtr.Zero) continue;
                        string sn = string.Empty;
                        try { Sprite sp = im.sprite; if (sp != null && sp.Pointer != IntPtr.Zero) sn = sp.name ?? string.Empty; } catch { }
                        if (!string.IsNullOrEmpty(sourceSpriteName) && string.Equals(sn, sourceSpriteName, StringComparison.Ordinal))
                        {
                            targetRt = im.transform != null ? im.transform.TryCast<RectTransform>() : null;
                            if (targetRt != null) break;
                        }
                    }
                    if (targetRt == null)
                    {
                        for (int i = 0; i < images.Length; i++)
                        {
                            Image im = images[i];
                            if (im == null || im.Pointer == IntPtr.Zero) continue;
                            targetRt = im.transform != null ? im.transform.TryCast<RectTransform>() : null;
                            if (targetRt != null) break;
                        }
                    }
                }
            }
            catch { }
            if (targetRt == null) return;
            if (!MeasureScreenRect(targetRt, out float minX, out float minY, out float maxX, out float maxY)) return;
            float w = maxX - minX;
            float h = maxY - minY;
            if (w > 0.5f && h > 0.5f)
            {
                float fx = targetScreenW > 1f ? targetScreenW / w : 1f;
                float fy = targetScreenH > 1f ? targetScreenH / h : 1f;
                float factor = Mathf.Min(fx, fy);
                if ((factor > 0.02f && factor < 0.98f) || (factor > 1.02f && factor < 50f))
                {
                    RectTransform? crt = clone.GetComponent<RectTransform>();
                    if (crt != null) crt.localScale = crt.localScale * factor;
                }
            }
            if (!MeasureScreenRect(targetRt, out minX, out minY, out maxX, out maxY)) return;
            RectTransform? wrt = wrapper.GetComponent<RectTransform>();
            RectTransform? cloneRt = clone.GetComponent<RectTransform>();
            if (wrt != null && cloneRt != null)
            {
                Camera? cam = null;
                try
                {
                    Canvas? canvas = wrt.GetComponentInParent<Canvas>();
                    if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                        cam = canvas.worldCamera;
                }
                catch { }
                Vector2 visCenter = new Vector2((minX + maxX) * 0.5f, (minY + maxY) * 0.5f);
                Vector2 rootScreen = RectTransformUtility.WorldToScreenPoint(cam, wrt.position);
                Vector2 delta = visCenter - rootScreen;
                float scale = canvasScale > 0f ? canvasScale : 1f;
                Vector2 cur = cloneRt.anchoredPosition;
                cloneRt.anchoredPosition = cur - new Vector2(delta.x / scale, delta.y / scale);
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBoardViewer] NormalizeSlotSize failed: {ex.Message}");
        }
    }

    private static void StripSlotScripts(GameObject clone)
    {
        var toDestroy = new List<Component>();
        try
        {
            var comps = clone.GetComponentsInChildren<Component>(true);
            if (comps == null) return;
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
                toDestroy.Add(comp);
            }
        }
        catch { }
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
            foreach (Graphic g in clone.GetComponentsInChildren<Graphic>(true))
            {
                if (g != null && g.Pointer != IntPtr.Zero) g.raycastTarget = false;
            }
        }
        catch { }
    }

    private static GameObject? FindLocalVisualDiceSourceGo()
    {
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm != null)
            {
                var hand = dm.GetAllGODicesOnHand();
                if (hand != null)
                {
                    for (int i = 0; i < hand.Length; i++)
                    {
                        GameObjectDice go = hand[i];
                        if (go == null) continue;
                        try
                        {
                            VisualDice vd = go.visuals;
                            if (vd != null && vd.Pointer != IntPtr.Zero && vd.gameObject != null && vd.gameObject.Pointer != IntPtr.Zero)
                                return vd.gameObject;
                        }
                        catch { }
                    }
                }
                var boardDice = dm.GetAllPlayerGODicesOnBoard();
                if (boardDice != null)
                {
                    for (int i = 0; i < boardDice.Length; i++)
                    {
                        GameObjectDice go = boardDice[i];
                        if (go == null) continue;
                        try
                        {
                            VisualDice vd = go.visuals;
                            if (vd != null && vd.Pointer != IntPtr.Zero && vd.gameObject != null && vd.gameObject.Pointer != IntPtr.Zero)
                                return vd.gameObject;
                        }
                        catch { }
                    }
                }
            }
            GameObjectDice[] all = UnityEngine.Object.FindObjectsOfType<GameObjectDice>();
            if (all != null)
            {
                foreach (GameObjectDice go in all)
                {
                    if (go == null) continue;
                    try
                    {
                        VisualDice vd = go.visuals;
                        if (vd != null && vd.Pointer != IntPtr.Zero && vd.gameObject != null && vd.gameObject.Pointer != IntPtr.Zero)
                            return vd.gameObject;
                    }
                    catch { }
                }
            }
        }
        catch { }
        return null;
    }

    private static CanvasScaler? FindSourceCanvasScaler(Canvas? sourceCanvas)
    {
        try
        {
            if (sourceCanvas == null || sourceCanvas.Pointer == IntPtr.Zero) return null;
            // 优先沿嵌套 Canvas 父链查找真正挂载的 CanvasScaler，避免只取到嵌套 Canvas 本身。
            Transform? cur = sourceCanvas.transform;
            for (int depth = 0; depth < 16 && cur != null && cur.Pointer != IntPtr.Zero; depth++)
            {
                CanvasScaler? sc = cur.GetComponent<CanvasScaler>();
                if (sc != null && sc.Pointer != IntPtr.Zero) return sc;
                cur = cur.parent;
            }
        }
        catch { }
        return null;
    }

    private void SyncViewerScalerFromSource(GameObject? sourceVisualGo)
    {
        try
        {
            if (sourceVisualGo == null || sourceVisualGo.Pointer == IntPtr.Zero) return;
            Canvas? sourceCanvas = sourceVisualGo.GetComponentInParent<Canvas>();
            float srcPpu = 100f;
            string sourceName = "none";
            bool scalerHit = false;
            if (sourceCanvas != null && sourceCanvas.Pointer != IntPtr.Zero)
            {
                try { sourceName = sourceCanvas.name ?? "canvas"; } catch { }
                CanvasScaler? srcScaler = FindSourceCanvasScaler(sourceCanvas);
                if (srcScaler != null)
                {
                    scalerHit = true;
                    try { srcPpu = srcScaler.referencePixelsPerUnit; } catch { srcPpu = 100f; }
                }
            }
            if (srcPpu <= 0.01f) srcPpu = 100f;
            CanvasScaler? viewerScaler = _canvasGo != null ? _canvasGo.GetComponent<CanvasScaler>() : null;
            if (viewerScaler != null && Mathf.Abs(_appliedRefPpu - srcPpu) > 0.001f)
            {
                viewerScaler.referencePixelsPerUnit = srcPpu;
                _appliedRefPpu = srcPpu;
            }
            VisualDice? srcVd = FindFirstComponent<VisualDice>(sourceVisualGo);
            DiceFaceMetrics src = MeasureDiceFaceMetrics(srcVd);
            float srcFaceH = src.TextDigitH > 0.5f ? src.TextDigitH : (src.ContainerH > 0.5f ? src.ContainerH : src.ImageDigitH);
            _sourceFaceBodyRatio = src.BodyH > 0.5f ? srcFaceH / src.BodyH : 0f;
            if (!_diceScaleDiagLogged)
            {
                _diceScaleDiagLogged = true;
                MelonLogger.Msg($"[CoopBoardViewer] dice scale sync srcRefPpu={srcPpu} scalerHit={(scalerHit ? 1 : 0)} srcCanvas={sourceName} " +
                                $"bodyH={src.BodyH:F1} faceH={srcFaceH:F1} ratio={_sourceFaceBodyRatio:F3} detail=[{src.Describe()}]");
                CoopDiagnosticsProbe.Record("ui", "teammate_board_dice_scale", new
                {
                    src_ref_ppu = Math.Round(srcPpu, 3),
                    src_scaler_hit = scalerHit,
                    src_canvas = sourceName,
                    src_body_h = Math.Round(src.BodyH, 2),
                    src_face_h = Math.Round(srcFaceH, 2),
                    src_face_ratio = Math.Round(_sourceFaceBodyRatio, 3),
                });
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBoardViewer] SyncViewerScalerFromSource failed: {ex.Message}");
        }
    }

    private struct DiceFaceMetrics
    {
        public float BodyH;
        public float ContainerH;
        public float ImageSelfH;
        public float TextH;
        public float TmpH;
        public bool ImgActive;
        public bool TxtActive;

        public float TextDigitH => TxtActive ? Mathf.Max(TextH, TmpH) : 0f;
        public float ImageDigitH => ImgActive ? ImageSelfH : 0f;

        public string Describe()
        {
            return $"body={BodyH:F1} container={ContainerH:F1} imgSelf={ImageSelfH:F1}(a={(ImgActive ? 1 : 0)}) " +
                   $"txt={TextH:F1}(a={(TxtActive ? 1 : 0)}) tmp={TmpH:F1}";
        }
    }

    private static float MeasureDicePartHeight(RectTransform? rt)
    {
        if (rt == null || rt.Pointer == IntPtr.Zero) return 0f;
        if (!MeasureScreenRect(rt, out float minX, out float minY, out float maxX, out float maxY)) return 0f;
        _ = minX; _ = maxX;
        return Mathf.Max(0f, maxY - minY);
    }

    private static DiceFaceMetrics MeasureDiceFaceMetrics(VisualDice? vd)
    {
        var m = new DiceFaceMetrics();
        try
        {
            if (vd == null || vd.Pointer == IntPtr.Zero) return m;
            RectTransform? bodyRt = null;
            try
            {
                Image body = vd.diceBodyImage;
                if (body != null && body.Pointer != IntPtr.Zero && body.transform != null)
                    bodyRt = body.transform.TryCast<RectTransform>();
            }
            catch { }
            m.BodyH = MeasureDicePartHeight(bodyRt);

            try
            {
                RectTransform? containerRt = vd.diceFaceImageRT;
                m.ContainerH = MeasureDicePartHeight(containerRt);
            }
            catch { }

            RectTransform? imageSelfRt = null;
            try
            {
                Image faceImg = vd.diceFaceImage;
                if (faceImg != null && faceImg.Pointer != IntPtr.Zero && faceImg.transform != null)
                {
                    imageSelfRt = faceImg.transform.TryCast<RectTransform>();
                    m.ImgActive = faceImg.gameObject != null && faceImg.gameObject.activeInHierarchy;
                }
            }
            catch { }
            m.ImageSelfH = MeasureDicePartHeight(imageSelfRt);

            try
            {
                CustomText faceText = vd.diceFaceText;
                if (faceText != null && faceText.Pointer != IntPtr.Zero)
                {
                    RectTransform? trt = faceText.rectTransform;
                    if (trt == null || trt.Pointer == IntPtr.Zero)
                    {
                        GameObject? tgo = faceText.gameObject;
                        if (tgo != null && tgo.Pointer != IntPtr.Zero) trt = tgo.transform.TryCast<RectTransform>();
                    }
                    if (trt != null && trt.Pointer != IntPtr.Zero)
                    {
                        m.TxtActive = trt.gameObject != null && trt.gameObject.activeInHierarchy;
                        m.TextH = MeasureDicePartHeight(trt);
                    }
                    GameObject? ctGo = faceText.gameObject;
                    if (ctGo != null && ctGo.Pointer != IntPtr.Zero)
                    {
                        TMP_Text[] tmps = ctGo.GetComponentsInChildren<TMP_Text>(true);
                        if (tmps != null)
                        {
                            for (int i = 0; i < tmps.Length; i++)
                            {
                                TMP_Text t = tmps[i];
                                if (t == null || t.Pointer == IntPtr.Zero) continue;
                                RectTransform? trt2 = t.transform != null ? t.transform.TryCast<RectTransform>() : null;
                                m.TmpH = Mathf.Max(m.TmpH, MeasureDicePartHeight(trt2));
                            }
                        }
                    }
                }
            }
            catch { }
        }
        catch { }
        return m;
    }

    private void CalibrateDiceFaceScale(VisualDice? cloneVd, GameObject? sourceVisualGo)
    {
        try
        {
            if (cloneVd == null || cloneVd.Pointer == IntPtr.Zero) return;
            VisualDice? sourceVd = sourceVisualGo != null ? FindFirstComponent<VisualDice>(sourceVisualGo) : null;
            if (sourceVd == null) return;
            DiceFaceMetrics src = MeasureDiceFaceMetrics(sourceVd);
            if (src.BodyH < 0.5f) return;

            float srcImgRatio = src.ImageDigitH / src.BodyH;
            float srcTextRatio = src.TextDigitH / src.BodyH;
            DiceFaceMetrics before = MeasureDiceFaceMetrics(cloneVd);
            float scaleApplied = 1f;
            string steps = string.Empty;

            if (src.ImageDigitH > 0.5f && src.ImgActive && srcImgRatio >= 0.05f && srcImgRatio <= 1.2f)
            {
                float cloneRatio = before.BodyH > 0.5f ? before.ImageDigitH / before.BodyH : 0f;
                if (cloneRatio > 0.002f && cloneRatio < srcImgRatio * 0.9f)
                {
                    float factor = Mathf.Clamp(srcImgRatio / cloneRatio, 1.02f, 5f);
                    try
                    {
                        Image faceImg = cloneVd.diceFaceImage;
                        RectTransform? rt = faceImg != null && faceImg.Pointer != IntPtr.Zero && faceImg.transform != null
                            ? faceImg.transform.TryCast<RectTransform>()
                            : null;
                        RectTransform? rootRt = cloneVd.transform != null ? cloneVd.transform.TryCast<RectTransform>() : null;
                        if (rt != null && rt.Pointer != IntPtr.Zero && (rootRt == null || rt != rootRt))
                        {
                            rt.localScale = rt.localScale * factor;
                            steps += $"img*{factor:F2} ";
                            scaleApplied *= factor;
                            before = MeasureDiceFaceMetrics(cloneVd);
                        }
                    }
                    catch { }
                }
            }

            if (src.TextDigitH > 0.5f && src.TxtActive && srcTextRatio >= 0.05f && srcTextRatio <= 1.2f)
            {
                float cloneRatio = before.BodyH > 0.5f ? before.TextDigitH / before.BodyH : 0f;
                if (cloneRatio > 0.002f && cloneRatio < srcTextRatio * 0.9f)
                {
                    float factor = Mathf.Clamp(srcTextRatio / cloneRatio, 1.02f, 5f);
                    try
                    {
                        CustomText ft = cloneVd.diceFaceText;
                        RectTransform? rt = ft != null && ft.Pointer != IntPtr.Zero ? ft.rectTransform : null;
                        RectTransform? rootRt = cloneVd.transform != null ? cloneVd.transform.TryCast<RectTransform>() : null;
                        if (rt != null && rt.Pointer != IntPtr.Zero && (rootRt == null || rt != rootRt))
                        {
                            rt.localScale = rt.localScale * factor;
                            steps += $"txt*{factor:F2} ";
                            scaleApplied *= factor;
                        }
                    }
                    catch { }
                }
            }

            DiceFaceMetrics after = MeasureDiceFaceMetrics(cloneVd);
            float finalRatio = 0f;
            if (after.BodyH > 0.5f)
            {
                // 与源 VisualDice 的激活分支保持一致，避免克隆残留分支导致统计值偏离实际骰面。
                if (src.TxtActive && after.TxtActive && after.TextDigitH > 0.5f)
                    finalRatio = after.TextDigitH / after.BodyH;
                else if (src.ImgActive && after.ImgActive && after.ImageDigitH > 0.5f)
                    finalRatio = after.ImageDigitH / after.BodyH;
                else if (after.TxtActive && after.TextDigitH > 0.5f)
                    finalRatio = after.TextDigitH / after.BodyH;
                else if (after.ImgActive && after.ImageDigitH > 0.5f)
                    finalRatio = after.ImageDigitH / after.BodyH;
                else if (after.ContainerH > 0.5f)
                    finalRatio = after.ContainerH / after.BodyH;
            }
            if (scaleApplied > 1.001f)
            {
                MelonLogger.Msg($"[CoopBoardViewer] dice face calibrated srcRatio(img={srcImgRatio:F3},txt={srcTextRatio:F3}) " +
                                $"steps={steps.Trim()} before=[{before.Describe()}] after=[{after.Describe()}] ratio={finalRatio:F3}");
            }
            if (finalRatio > 0.001f)
                _viewerFaceRatio = Mathf.Min(_viewerFaceRatio, finalRatio);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBoardViewer] CalibrateDiceFaceScale failed: {ex.Message}");
        }
    }

    private GameObject? TryBuildNativeDice(GameObject sourceVisualGo, Transform parent, string compressed, int faceIndex, int faceValue, bool isOnBoard, float targetPx)
    {
        if (sourceVisualGo == null || sourceVisualGo.Pointer == IntPtr.Zero) return null;
        if (string.IsNullOrWhiteSpace(compressed)) return null;
        GameObject? stage = null;
        GameObject? wrapper = null;
        GameObject? clone = null;
        try
        {
            ActiveDice active = new ActiveDice(compressed);
            if (active.faces != null)
            {
                try
                {
                    var faceList = active.faces.activeFaces;
                    bool matched = false;
                    if (faceList != null && faceValue > 0)
                    {
                        for (int i = 0; i < faceList.Count; i++)
                        {
                            ActiveFace af = faceList[i];
                            if (af == null) continue;
                            if ((int)af.currentFaceValue == faceValue || (int)af.baseFaceValue == faceValue)
                            {
                                active.faces.currentFaceIndex = i;
                                active.faces.currentFace = af;
                                matched = true;
                                break;
                            }
                        }
                    }
                    if (!matched)
                    {
                        if (faceIndex >= 0) active.faces.SetFace(faceIndex);
                        else if (faceValue > 0 && faceValue <= 15) active.faces.SetFace((DiceData.Face)faceValue);
                    }
                }
                catch { }
            }
            stage = new GameObject("DitdCoop_ViewerDiceStage");
            stage.SetActive(false);
            clone = UnityEngine.Object.Instantiate<GameObject>(sourceVisualGo, stage.transform);
            if (clone == null || clone.Pointer == IntPtr.Zero) return null;
            clone.SetActive(false);
            StripViewerDiceScripts(clone);
            VisualDice? vd = FindFirstComponent<VisualDice>(clone);
            if (vd == null || vd.Pointer == IntPtr.Zero)
            {
                DestroyStage(stage, clone);
                return null;
            }
            try { vd.unparentShadowOnAwake = false; } catch { }
            try
            {
                if (vd.diceShadowImage != null && vd.diceShadowImage.Pointer != IntPtr.Zero)
                    vd.diceShadowImage.gameObject.SetActive(false);
            }
            catch { }

            wrapper = new GameObject("ViewerDiceRoot");
            wrapper.transform.SetParent(parent, false);
            RectTransform wrt = EnsureRect(wrapper);
            wrt.anchorMin = new Vector2(0.5f, 0.5f);
            wrt.anchorMax = new Vector2(0.5f, 0.5f);
            wrt.pivot = new Vector2(0.5f, 0.5f);
            wrt.anchoredPosition = Vector2.zero;
            float canvasScale = 1f;
            try
            {
                Canvas? canvas = wrt.GetComponentInParent<Canvas>();
                if (canvas != null && canvas.scaleFactor > 0f) canvasScale = canvas.scaleFactor;
            }
            catch { }
            wrt.sizeDelta = new Vector2(targetPx / canvasScale, targetPx / canvasScale);

            clone.name = "ViewerDice";
            try { clone.transform.SetParent(wrapper.transform, false); } catch { clone.transform.SetParent(wrapper.transform, true); }
            RectTransform? rt = clone.GetComponent<RectTransform>();
            if (rt != null)
            {
                rt.anchorMin = new Vector2(0.5f, 0.5f);
                rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.anchoredPosition = Vector2.zero;
            }
            wrapper.SetActive(true);
            clone.SetActive(true);
            try { vd.RefreshDiceImages(active, isOnBoard, false, false, false, false); } catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBoardViewer] RefreshDiceImages failed: {ex.Message}");
                DestroyStage(stage, clone);
                try { UnityEngine.Object.DestroyImmediate(wrapper); } catch { }
                return null;
            }
            try
            {
                if (active.faces != null)
                    vd.RefreshFaceValue(active.faces, false);
            }
            catch { }
            CalibrateDiceFaceScale(vd, sourceVisualGo);
            NormalizeDiceVisualSize(clone, wrapper, targetPx, canvasScale);
            try { UnityEngine.Object.DestroyImmediate(stage); stage = null; } catch { }
            return wrapper;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBoardViewer] TryBuildNativeDice failed: {ex.Message}");
            try { DestroyStage(stage, clone); } catch { }
            try { if (wrapper != null && wrapper.Pointer != IntPtr.Zero) UnityEngine.Object.DestroyImmediate(wrapper); } catch { }
            return null;
        }
    }

    private static void NormalizeDiceVisualSize(GameObject clone, GameObject wrapper, float targetScreenW, float canvasScale)
    {
        try
        {
            if (!MeasureGraphicsScreenRect(clone.transform, out float minX, out float minY, out float maxX, out float maxY)) return;
            float w = maxX - minX;
            if (w < 0.5f) return;
            float factor = targetScreenW > 1f ? targetScreenW / w : 1f;
            if ((factor > 0.02f && factor < 0.98f) || (factor > 1.02f && factor < 50f))
            {
                RectTransform? crt = clone.GetComponent<RectTransform>();
                if (crt != null) crt.localScale = crt.localScale * factor;
            }
            if (!MeasureGraphicsScreenRect(clone.transform, out minX, out minY, out maxX, out maxY)) return;
            RectTransform? wrt = wrapper.GetComponent<RectTransform>();
            RectTransform? cloneRt = clone.GetComponent<RectTransform>();
            if (wrt == null || cloneRt == null) return;
            Camera? cam = null;
            try
            {
                Canvas? canvas = wrt.GetComponentInParent<Canvas>();
                if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                    cam = canvas.worldCamera;
            }
            catch { }
            Vector2 visCenter = new Vector2((minX + maxX) * 0.5f, (minY + maxY) * 0.5f);
            Vector2 rootScreen = RectTransformUtility.WorldToScreenPoint(cam, wrt.position);
            Vector2 delta = visCenter - rootScreen;
            float scale = canvasScale > 0f ? canvasScale : 1f;
            cloneRt.anchoredPosition = cloneRt.anchoredPosition - new Vector2(delta.x / scale, delta.y / scale);
        }
        catch { }
    }

    private static float MeasureScreenWidth(RectTransform rt)
    {
        try
        {
            if (MeasureScreenRect(rt, out float minX, out float minY, out float maxX, out float maxY))
                return maxX - minX;
        }
        catch { }
        return 0f;
    }

    private static bool MeasureGraphicsScreenRect(Transform root, out float minX, out float minY, out float maxX, out float maxY)
    {
        minX = minY = maxX = maxY = 0f;
        try
        {
            if (root == null) return false;
            Camera? cam = null;
            try
            {
                Canvas? canvas = root.GetComponentInParent<Canvas>();
                if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                    cam = canvas.worldCamera;
            }
            catch { }
            Graphic[] graphics = root.GetComponentsInChildren<Graphic>(true);
            if (graphics == null) return false;
            bool any = false;
            minX = float.MaxValue;
            maxX = float.MinValue;
            minY = float.MaxValue;
            maxY = float.MinValue;
            foreach (Graphic g in graphics)
            {
                if (g == null || g.Pointer == IntPtr.Zero) continue;
                try
                {
                    if (!g.enabled || !g.gameObject.activeInHierarchy) continue;
                }
                catch { continue; }
                Transform? gt = g.transform;
                RectTransform? grt = gt != null ? gt.TryCast<RectTransform>() : null;
                if (grt == null) continue;
                Rect gr = grt.rect;
                Vector3 c0 = grt.TransformPoint(new Vector3(gr.xMin, gr.yMin, 0f));
                Vector3 c1 = grt.TransformPoint(new Vector3(gr.xMax, gr.yMin, 0f));
                Vector3 c2 = grt.TransformPoint(new Vector3(gr.xMax, gr.yMax, 0f));
                Vector3 c3 = grt.TransformPoint(new Vector3(gr.xMin, gr.yMax, 0f));
                Vector2 s0 = RectTransformUtility.WorldToScreenPoint(cam, c0);
                Vector2 s1 = RectTransformUtility.WorldToScreenPoint(cam, c1);
                Vector2 s2 = RectTransformUtility.WorldToScreenPoint(cam, c2);
                Vector2 s3 = RectTransformUtility.WorldToScreenPoint(cam, c3);
                if (s0.x < minX) minX = s0.x;
                if (s1.x < minX) minX = s1.x;
                if (s2.x < minX) minX = s2.x;
                if (s3.x < minX) minX = s3.x;
                if (s0.x > maxX) maxX = s0.x;
                if (s1.x > maxX) maxX = s1.x;
                if (s2.x > maxX) maxX = s2.x;
                if (s3.x > maxX) maxX = s3.x;
                if (s0.y < minY) minY = s0.y;
                if (s1.y < minY) minY = s1.y;
                if (s2.y < minY) minY = s2.y;
                if (s3.y < minY) minY = s3.y;
                if (s0.y > maxY) maxY = s0.y;
                if (s1.y > maxY) maxY = s1.y;
                if (s2.y > maxY) maxY = s2.y;
                if (s3.y > maxY) maxY = s3.y;
                any = true;
            }
            return any && maxX - minX > 0.1f && maxY - minY > 0.1f;
        }
        catch { return false; }
    }

    private static bool MeasureScreenRect(RectTransform rt, out float minX, out float minY, out float maxX, out float maxY)
    {
        minX = minY = maxX = maxY = 0f;
        try
        {
            Camera? cam = null;
            try
            {
                Canvas? canvas = rt.GetComponentInParent<Canvas>();
                if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                    cam = canvas.worldCamera;
            }
            catch { }
            Rect rr = rt.rect;
            Vector3 c0 = rt.TransformPoint(new Vector3(rr.xMin, rr.yMin, 0f));
            Vector3 c1 = rt.TransformPoint(new Vector3(rr.xMax, rr.yMin, 0f));
            Vector3 c2 = rt.TransformPoint(new Vector3(rr.xMax, rr.yMax, 0f));
            Vector3 c3 = rt.TransformPoint(new Vector3(rr.xMin, rr.yMax, 0f));
            Vector2 s0 = RectTransformUtility.WorldToScreenPoint(cam, c0);
            Vector2 s1 = RectTransformUtility.WorldToScreenPoint(cam, c1);
            Vector2 s2 = RectTransformUtility.WorldToScreenPoint(cam, c2);
            Vector2 s3 = RectTransformUtility.WorldToScreenPoint(cam, c3);
            minX = Mathf.Min(Mathf.Min(s0.x, s1.x), Mathf.Min(s2.x, s3.x));
            maxX = Mathf.Max(Mathf.Max(s0.x, s1.x), Mathf.Max(s2.x, s3.x));
            minY = Mathf.Min(Mathf.Min(s0.y, s1.y), Mathf.Min(s2.y, s3.y));
            maxY = Mathf.Max(Mathf.Max(s0.y, s1.y), Mathf.Max(s2.y, s3.y));
            return maxX - minX > 0.1f && maxY - minY > 0.1f;
        }
        catch { return false; }
    }

    private static void StripViewerDiceScripts(GameObject clone)
    {
        var toDestroy = new List<Component>();
        try
        {
            var comps = clone.GetComponentsInChildren<Component>(true);
            if (comps == null) return;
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
                if (comp.TryCast<VisualDice>() != null) continue;
                if (comp.TryCast<CustomText>() != null) continue;
                if (comp.TryCast<Il2Cpp.Selectable>() != null
                    || comp.TryCast<UnityEngine.UI.Selectable>() != null
                    || comp.TryCast<Button>() != null
                    || comp.TryCast<GraphicRaycaster>() != null
                    || comp.TryCast<Tooltip>() != null
                    || comp.TryCast<AttachedTooltip>() != null
                    || comp.TryCast<Collider>() != null
                    || comp.TryCast<Collider2D>() != null)
                {
                    toDestroy.Add(comp);
                    continue;
                }
            }
        }
        catch { }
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
            foreach (Graphic g in clone.GetComponentsInChildren<Graphic>(true))
            {
                if (g != null && g.Pointer != IntPtr.Zero) g.raycastTarget = false;
            }
        }
        catch { }
    }

    private static void DestroyStage(GameObject? stage, GameObject? clone)
    {
        try { if (clone != null && clone.Pointer != IntPtr.Zero) UnityEngine.Object.DestroyImmediate(clone); } catch { }
        try { if (stage != null && stage.Pointer != IntPtr.Zero) UnityEngine.Object.DestroyImmediate(stage); } catch { }
    }

    private GameObject BuildFallbackDie(Transform parent, string diceType, int faceValue, List<string>? properties, float size)
    {
        var go = new GameObject("FallbackDie");
        go.transform.SetParent(parent, false);
        RectTransform rt = EnsureRect(go);
        rt.anchorMin = new Vector2(0.5f, 0.5f);
        rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = new Vector2(size, size);
        Image bg = go.AddComponent<Image>();
        bg.color = FallbackDiceColor(diceType);
        bg.raycastTarget = false;
        AddBorder(go.transform, new Color(0.08f, 0.06f, 0.05f, 0.95f), 2f);
        TMP_Text text = CreateStretchText("Face", go.transform, 0f, new Color(1f, 0.97f, 0.9f, 1f), TextAlignmentOptions.Center);
        text.fontSize = Mathf.Max(12f, size * 0.45f);
        text.text = faceValue.ToString();
        ApplyOutline(text, new Color32(18, 12, 10, 245));
        if (properties != null && properties.Count > 0)
        {
            TMP_Text prop = CreateStretchText("Prop", go.transform, 0f, new Color(0.8f, 1f, 0.95f, 1f), TextAlignmentOptions.Bottom);
            prop.fontSize = 7f;
            prop.text = properties.Count > 2 ? "+" : string.Empty;
        }
        return go;
    }

    private static Color FallbackDiceColor(string diceType)
    {
        string t = (diceType ?? string.Empty).ToLowerInvariant();
        if (t.StartsWith("attack") || t.Contains("attack") || t.Contains("backstab") || t.Contains("lethal") || t.Contains("puncture") || t.Contains("sting"))
            return new Color(0.76f, 0.22f, 0.2f, 0.98f);
        if (t.Contains("block") || t.Contains("fortify") || t.Contains("barrier"))
            return new Color(0.22f, 0.46f, 0.78f, 0.98f);
        if (t.Contains("heal") || t.Contains("regen"))
            return new Color(0.25f, 0.66f, 0.34f, 0.98f);
        if (t.Contains("boost") || t.Contains("mirror"))
            return new Color(0.55f, 0.3f, 0.72f, 0.98f);
        if (t.Contains("poison") || t.Contains("thorns") || t.Contains("void") || t.Contains("hollower"))
            return new Color(0.18f, 0.62f, 0.66f, 0.98f);
        if (t.Contains("coin") || t.Contains("prism") || t.Contains("terrain") || t.Contains("neutral") || t.Contains("energizer"))
            return new Color(0.78f, 0.62f, 0.22f, 0.98f);
        return new Color(0.55f, 0.42f, 0.55f, 0.98f);
    }

    private static T? FindFirstComponent<T>(GameObject go) where T : Component
    {
        try
        {
            var comps = go.GetComponentsInChildren<Component>(true);
            if (comps == null) return null;
            foreach (Component c in comps)
            {
                if (c == null || c.Pointer == IntPtr.Zero) continue;
                T? typed = c.TryCast<T>();
                if (typed != null && typed.Pointer != IntPtr.Zero) return typed;
            }
        }
        catch { }
        return null;
    }

    private static RectTransform EnsureRect(GameObject go)
    {
        RectTransform? rt = go.GetComponent<RectTransform>();
        if (rt == null) rt = go.AddComponent<RectTransform>();
        return rt;
    }

    private static void AddBorder(Transform parent, Color color, float thickness)
    {
        CreateBorderLine(parent, new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, thickness), color);
        CreateBorderLine(parent, new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0.5f, 0f), new Vector2(0f, thickness), color);
        CreateBorderLine(parent, new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(thickness, 0f), color);
        CreateBorderLine(parent, new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(thickness, 0f), color);
    }

    private static Image CreateBorderLine(Transform parent, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 sizeDelta, Color color)
    {
        var go = new GameObject("Border");
        go.transform.SetParent(parent, false);
        RectTransform rt = EnsureRect(go);
        rt.anchorMin = anchorMin;
        rt.anchorMax = anchorMax;
        rt.pivot = pivot;
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = sizeDelta;
        Image img = go.AddComponent<Image>();
        img.color = color;
        img.raycastTarget = false;
        return img;
    }

    private TMP_Text CreateText(string name, Transform parent, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 anchoredPos, float fontSize, Color color, TextAlignmentOptions alignment)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        RectTransform rt = go.AddComponent<RectTransform>();
        rt.anchorMin = anchorMin;
        rt.anchorMax = anchorMax;
        rt.pivot = pivot;
        rt.anchoredPosition = anchoredPos;
        rt.sizeDelta = new Vector2(200f, 20f);
        TextMeshProUGUI text = go.AddComponent<TextMeshProUGUI>();
        TMP_FontAsset? font = _fontProvider();
        if (font != null) text.font = font;
        text.fontSize = fontSize;
        text.alignment = alignment;
        text.color = color;
        text.raycastTarget = false;
        text.enableWordWrapping = false;
        text.overflowMode = TextOverflowModes.Ellipsis;
        text.text = string.Empty;
        return text;
    }

    private TMP_Text CreateStretchText(string name, Transform parent, float insetX, Color color, TextAlignmentOptions alignment)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        RectTransform rt = go.AddComponent<RectTransform>();
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(insetX, 0f);
        rt.offsetMax = new Vector2(-insetX, 0f);
        TextMeshProUGUI text = go.AddComponent<TextMeshProUGUI>();
        TMP_FontAsset? font = _fontProvider();
        if (font != null) text.font = font;
        text.fontSize = 10f;
        text.alignment = alignment;
        text.color = color;
        text.raycastTarget = false;
        text.enableWordWrapping = false;
        text.overflowMode = TextOverflowModes.Overflow;
        text.text = string.Empty;
        return text;
    }

    private static void ApplyOutline(TMP_Text text, Color32 color, float width = 0.18f)
    {
        try
        {
            text.fontStyle = FontStyles.Bold;
            text.outlineColor = color;
            text.outlineWidth = width;
        }
        catch { }
    }

    private void DisposeUi()
    {
        RestoreLocalBoardVisuals();
        RestoreGameCursorSorting();
        foreach (GameObject go in _slotWidgets) { try { if (go != null) UnityEngine.Object.Destroy(go); } catch { } }
        _slotWidgets.Clear();
        foreach (GameObject go in _handDiceWidgets) { try { if (go != null) UnityEngine.Object.Destroy(go); } catch { } }
        _handDiceWidgets.Clear();
        _slotHits.Clear();
        if (_canvasGo != null)
        {
            try { UnityEngine.Object.Destroy(_canvasGo); } catch { }
            _canvasGo = null;
        }
        _canvas = null;
        _root = null;
        _boardBg = null;
        _slotLayer = null;
        _handArea = null;
        _handLabel = null;
        _titleText = null;
        _energyText = null;
        _backText = null;
        _emptyHint = null;
        _headerGo = null;
        _built = false;
        _renderKey = string.Empty;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeUi();
    }
}
