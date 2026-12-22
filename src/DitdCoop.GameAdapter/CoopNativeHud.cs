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
using UnityEngine.Events;
using UnityEngine.UI;

namespace DitdCoop.GameAdapter;

/// <summary>
/// 原生风格 Canvas/TMP 联机 HUD：
/// 左上角默认收起的可折叠队伍胶囊、队友头顶原版红心/蓝盾与脚下紧凑名牌、
/// 顶部状态提示条与自动跟随游戏语言的双语文本；非交互元素关闭 raycastTarget。
/// </summary>
public sealed class CoopNativeHud : System.IDisposable
{
    private const float PartyToggleX = 12f;
    private const float PartyToggleY = -34f;
    private const float PartyToggleWidth = 132f;
    private const float PartyToggleHeight = 24f;
    private const float PartyCardX = 12f;
    private const float PartyCardY = -64f;
    private const float PartyCardWidth = 210f;
    private const float PartyCardHeight = 62f;
    private const float PartyCardGap = 5f;
    private const float NameplateWidth = 160f;
    private const float NameplateHeight = 22f;
    private const float NameplateSwapWidth = 36f;
    private const float NameplateBoardWidth = 44f;
    private const float HotZoneWidth = 142f;
    private const float HotZoneHeight = 176f;
    private const float TopStatusY = -84f;
    private const float TopToastY = -112f;

    private sealed class CardWidget
    {
        public int PlayerId;
        public GameObject Root = null!;
        public Button Button = null!;
        public Image Bg = null!;
        public Image Badge = null!;
        public TMP_Text BadgeText = null!;
        public TMP_Text NameText = null!;
        public TMP_Text StatusText = null!;
        public Image HpFill = null!;
        public Image ShieldFill = null!;
        public TMP_Text HpText = null!;
        public TMP_Text BattleText = null!;
        public TMP_Text GiftText = null!;
        public Button BoardButton = null!;
        public TMP_Text BoardText = null!;
        public string LastName = string.Empty;
        public string LastChar = string.Empty;
    }

    private sealed class WorldWidget
    {
        public int PlayerId;
        public GameObject HeadRoot = null!;
        public Image HeartImage = null!;
        public Image HeartBg = null!;
        public TMP_Text HeadHpText = null!;
        public Image BlockImage = null!;
        public TMP_Text HeadBlockText = null!;
        public GameObject Root = null!;
        public Image FootBg = null!;
        public TMP_Text NameText = null!;
        public Button SwapButton = null!;
        public TMP_Text SwapText = null!;
        public GameObject DownedBadge = null!;
        public TMP_Text DownedBadgeText = null!;
        public GameObject BoardButtonRoot = null!;
        public Button BoardButton = null!;
        public TMP_Text BoardButtonText = null!;
        public GameObject ExtraRow = null!;
        public Image SwapImage = null!;
        public string PotionKey = string.Empty;
        public string DonateKey = string.Empty;
        public string LangKey = string.Empty;
        public string LastHeartSprite = string.Empty;
        public string LastBlockSprite = string.Empty;
        public readonly List<GameObject> ExtraButtons = new();
    }

    private sealed class HotZoneWidget
    {
        public int PlayerId;
        public GameObject Root = null!;
        public Image Fill = null!;
        public Image[] Borders = Array.Empty<Image>();
        public TMP_Text Hint = null!;
    }

    private readonly CoopRuntimeController _controller;
    private GameObject? _canvasGo;
    private Canvas? _canvas;
    private RectTransform? _topLeftLayer;
    private RectTransform? _hotZoneLayer;
    private RectTransform? _worldLayer;
    private RectTransform? _topCenterLayer;
    private GameObject? _statusBarRoot;
    private TMP_Text? _statusText;
    private TMP_Text? _toastText;
    private TMP_Text? _statusNoticeText;
    private GameObject? _partyToggleRoot;
    private Image? _partyToggleBg;
    private TMP_Text? _partyToggleText;
    private Button? _partyToggleButton;
    private TMP_FontAsset? _font;
    private string _fontMode = "hd";
    private CoopHudLanguageMode _hudLangMode = CoopHudLanguageMode.Auto;
    private CoopHudLanguage _resolvedLang = CoopHudLanguage.EnUS;
    private bool _gameIsChinese;
    private long _lastLanguageCheckMs;
    private bool _partyPanelExpanded;
    private bool _built;
    private bool _disposed;
    private long _lastFontAttemptMs;
    private string _lastToastMessage = string.Empty;
    private float _toastUntil;
    private bool _toastOk = true;
    private readonly Dictionary<int, CardWidget> _cards = new();
    private readonly Dictionary<int, WorldWidget> _worldWidgets = new();
    private readonly Dictionary<int, HotZoneWidget> _hotZones = new();
    private readonly Dictionary<string, Sprite?> _spriteCache = new();
    private CoopTeammateBoardViewer? _boardViewer;
    private int _missingCjkCount;
    private string _missingCjkChars = string.Empty;

    public CoopNativeHud(CoopRuntimeController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _fontMode = LoadFontMode();
        _hudLangMode = LoadHudLanguageMode();
        _partyPanelExpanded = LoadPartyPanelExpanded();
        RefreshLanguage(force: true);
    }

    public bool IsActive => _built && _canvasGo != null && _canvasGo.activeInHierarchy;
    public string FontMode => _fontMode;
    public bool IsPixelFontMode => string.Equals(_fontMode, "pixel", StringComparison.OrdinalIgnoreCase);
    public string HudLanguageMode => CoopHudStrings.NormalizeMode(_hudLangMode);
    public string HudLanguageResolved => CoopHudStrings.ResolveCode(_resolvedLang);
    public bool PartyPanelExpanded => _partyPanelExpanded;
    public TMP_FontAsset? FontAsset => _font;
    public CoopTeammateBoardViewer BoardViewer => _boardViewer ??= new CoopTeammateBoardViewer(_controller, () => _font);
    public int MissingCjkCount => _missingCjkCount;
    public string MissingCjkChars => _missingCjkChars;
    public void RefreshLanguageFromGame() => RefreshLanguage(force: true);
    public bool DonateBarVisible { get; private set; }
    public int SupportablePotionCount { get; private set; }
    public int GiftHighlightVisibleCount { get; private set; }
    public CoopHudLanguage ResolvedLanguage => _resolvedLang;

    /// <summary>在游戏内高清 CJK 字体与像素字体之间切换，并持久化到 MelonPreferences。</summary>
    public string ToggleFontMode()
    {
        _fontMode = IsPixelFontMode ? "hd" : "pixel";
        SaveFontMode(_fontMode);
        DestroyUiObjects();
        MelonLogger.Msg($"[CoopNativeHud] font mode switched to {_fontMode}");
        return _fontMode;
    }

    private static string LoadFontMode()
    {
        string raw = CoopPreferences.Read("HudFontMode", "hd", "Native HUD font: hd (in-game CJK) or pixel");
        if (string.IsNullOrWhiteSpace(raw)) raw = "hd";
        string? env = Environment.GetEnvironmentVariable("DITD_COOP_HUD_FONT");
        if (!string.IsNullOrWhiteSpace(env)) raw = env.Trim();
        return string.Equals(raw.Trim(), "pixel", StringComparison.OrdinalIgnoreCase) ? "pixel" : "hd";
    }

    private static void SaveFontMode(string mode)
    {
        CoopPreferences.Write("HudFontMode", mode, "hd", "Native HUD font: hd (in-game CJK) or pixel");
    }

    private static CoopHudLanguageMode LoadHudLanguageMode()
    {
        string raw = CoopPreferences.Read("HudLanguageMode", "auto", "Native HUD language: auto, zh, en");
        if (string.IsNullOrWhiteSpace(raw)) raw = "auto";
        string? env = Environment.GetEnvironmentVariable("DITD_COOP_HUD_LANG");
        if (!string.IsNullOrWhiteSpace(env)) raw = env.Trim();
        return CoopHudStrings.ParseMode(raw);
    }

    private static void SaveHudLanguageMode(CoopHudLanguageMode mode)
    {
        CoopPreferences.Write("HudLanguageMode", CoopHudStrings.NormalizeMode(mode), "auto", "Native HUD language: auto, zh, en");
    }

    private static bool LoadPartyPanelExpanded()
    {
        return CoopPreferences.Read("PartyPanelExpanded", false, "Native HUD party panel expanded by default");
    }

    private static void SavePartyPanelExpanded(bool expanded)
    {
        CoopPreferences.Write("PartyPanelExpanded", expanded, false, "Native HUD party panel expanded by default");
    }

    public string SetLanguageMode(string raw)
    {
        _hudLangMode = CoopHudStrings.ParseMode(raw);
        SaveHudLanguageMode(_hudLangMode);
        RefreshLanguage(force: true);
        MelonLogger.Msg($"[CoopNativeHud] hud lang mode={HudLanguageMode} resolved={HudLanguageResolved}");
        return CoopHudStrings.NormalizeMode(_hudLangMode);
    }

    public string CycleLanguageMode()
    {
        CoopHudLanguageMode next = _hudLangMode switch
        {
            CoopHudLanguageMode.Auto => CoopHudLanguageMode.ZhCN,
            CoopHudLanguageMode.ZhCN => CoopHudLanguageMode.EnUS,
            _ => CoopHudLanguageMode.Auto,
        };
        return SetLanguageMode(CoopHudStrings.NormalizeMode(next));
    }

    public bool SetPartyPanelExpanded(bool expanded)
    {
        _partyPanelExpanded = expanded;
        SavePartyPanelExpanded(expanded);
        if (_partyToggleText != null)
            _partyToggleText.text = BuildPartyToggleSummary(_controller.Session);
        MelonLogger.Msg($"[CoopNativeHud] party panel expanded={_partyPanelExpanded}");
        return _partyPanelExpanded;
    }

    public bool TogglePartyPanel()
    {
        return SetPartyPanelExpanded(!_partyPanelExpanded);
    }

    private void RefreshLanguage(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && now - _lastLanguageCheckMs < 500) return;
        _lastLanguageCheckMs = now;
        bool previousChinese = _gameIsChinese;
        try { _gameIsChinese = SafeGameApi.IsGameChineseLanguage(); }
        catch { _gameIsChinese = false; }
        CoopHudLanguage resolved = CoopHudStrings.Resolve(_hudLangMode, _gameIsChinese);
        if (force || resolved != _resolvedLang || previousChinese != _gameIsChinese)
        {
            _resolvedLang = resolved;
            MelonLogger.Msg($"[CoopNativeHud] language mode={HudLanguageMode} gameChinese={_gameIsChinese} resolved={HudLanguageResolved}");
        }
    }

    public void ShowToast(string message, bool ok)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _lastToastMessage = message.Trim();
        _toastUntil = Time.time + 1.8f;
        _toastOk = ok;
        if (_toastText != null)
        {
            _toastText.text = _lastToastMessage;
            _toastText.color = ok ? new Color(0.75f, 1f, 0.82f, 1f) : new Color(1f, 0.55f, 0.55f, 1f);
            _toastText.gameObject.SetActive(true);
        }
    }

    public void Update()
    {
        if (_disposed) return;
        try
        {
            RefreshLanguage(force: false);
            CoopSession? session = _controller.Session;
            if (session == null || session.State == CoopSessionState.Disconnected || session.State == CoopSessionState.Lobby)
            {
                if (_canvasGo != null) _canvasGo.SetActive(false);
                BoardViewer.Update(null);
                return;
            }

            if (!_built)
            {
                long now = Environment.TickCount64;
                if (now - _lastFontAttemptMs < 300) return;
                _lastFontAttemptMs = now;
                if (!EnsureBuilt()) return;
            }
            if (_canvasGo == null) return;
            _canvasGo.SetActive(true);

            // 每帧从当前状态重算，避免药水/匀血条件消失后 UI 状态字段残留假阳性。
            SupportablePotionCount = 0;
            DonateBarVisible = false;
            UpdatePartyCards(session);
            UpdateWorldWidgets(session);
            // 松手检测必须先于热区按当前选中态重算，避免同帧清空选中态时旧热区提前隐藏
            TryHandleGiftDragRelease();
            UpdateHotZones(session);
            UpdateTopStatus(session);
            UpdateToast();
            BoardViewer.Update(session);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopNativeHud] Update failed: {ex.Message}");
        }
    }

    private bool EnsureBuilt()
    {
        if (_built) return true;
        _font = FindFont(_fontMode);
        if (_font == null || _font.Pointer == IntPtr.Zero) return false;
        RunFontSelfCheck(_font);

        _canvasGo = new GameObject("DitdCoop_NativeHudCanvas");
        try { UnityEngine.Object.DontDestroyOnLoad(_canvasGo); }
        catch (Exception ex) { MelonLogger.Warning($"[CoopNativeHud] DontDestroyOnLoad failed: {ex.Message}"); }
        _canvas = _canvasGo.AddComponent<Canvas>();
        _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        _canvas.sortingOrder = 50;
        CanvasScaler scaler = _canvasGo.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1280f, 720f);
        scaler.matchWidthOrHeight = 0.5f;
        _canvasGo.AddComponent<GraphicRaycaster>();

        _topLeftLayer = CreateLayer("TopLeft", new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f));
        _hotZoneLayer = CreateLayer("HotZones", new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(0f, 0f));
        _worldLayer = CreateLayer("WorldLayer", new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(0f, 0f));
        _topCenterLayer = CreateLayer("TopCenter", new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0.5f, 1f));

        BuildPartyToggle();
        BuildStatusBar();
        _built = true;
        MelonLogger.Msg($"[CoopNativeHud] canvas built with font={(_font != null ? _font.name : "null")} lang={HudLanguageMode}/{HudLanguageResolved} partyExpanded={_partyPanelExpanded}");
        return true;
    }

    private RectTransform CreateLayer(string name, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot)
    {
        var go = new GameObject(name);
        go.transform.SetParent(_canvasGo!.transform, false);
        RectTransform rt = go.AddComponent<RectTransform>();
        rt.anchorMin = anchorMin;
        rt.anchorMax = anchorMax;
        rt.pivot = pivot;
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = Vector2.zero;
        return rt;
    }

    private static TMP_FontAsset? FindFont(string mode)
    {
        // 默认使用游戏自带高清 LiberationSans SDF，并挂载游戏内 NotoSansSC 作为中文 fallback；
        // pixel 模式提供 4x3 像素字体作为可选项，避免标题描边字体在小字号下糊成块。
        var fonts = new List<TMP_FontAsset>();
        var seen = new HashSet<IntPtr>();
        void Consider(TMP_FontAsset? f)
        {
            if (f == null || f.Pointer == IntPtr.Zero) return;
            if (!seen.Add(f.Pointer)) return;
            fonts.Add(f);
        }
        try
        {
            TMP_FontAsset[] all = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
            if (all != null)
            {
                for (int i = 0; i < all.Length; i++) Consider(all[i]);
            }
        }
        catch { }
        try
        {
            TMP_Text[] texts = UnityEngine.Object.FindObjectsOfType<TMP_Text>();
            if (texts != null)
            {
                for (int i = 0; i < texts.Length; i++)
                {
                    TMP_Text? t = texts[i];
                    if (t == null) continue;
                    TMP_FontAsset? f = null;
                    try { f = t.font; } catch { }
                    Consider(f);
                }
            }
        }
        catch { }
        try { Consider(TMP_Settings.defaultFontAsset); } catch { }
        try { Consider(TMP_Settings.GetFontAsset()); } catch { }

        TMP_FontAsset? Pick(params string[] preferred)
        {
            foreach (string want in preferred)
            {
                foreach (TMP_FontAsset f in fonts)
                {
                    string n = string.Empty;
                    try { n = f.name ?? string.Empty; } catch { }
                    if (string.Equals(n, want, StringComparison.OrdinalIgnoreCase)) return f;
                }
            }
            return null;
        }

        TMP_FontAsset? choice;
        if (string.Equals(mode, "pixel", StringComparison.OrdinalIgnoreCase))
        {
            choice = Pick("4x3-pixel SDF", "m3x6 SDF", "HeartbitXX SDF");
        }
        else
        {
            choice = Pick("LiberationSans SDF");
            if (choice != null)
            {
                TMP_FontAsset? cjkFallback = Pick("NotoSansSC-Bold LW", "NotoSansSC-Bold");
                if (cjkFallback != null)
                {
                    try
                    {
                        TMP_FontAsset clone = UnityEngine.Object.Instantiate(choice);
                        if (clone != null && clone.Pointer != IntPtr.Zero)
                        {
                            try { clone.name = "CoopHudHD_LatinCJK"; } catch { }
                            var fb = new Il2CppSystem.Collections.Generic.List<TMP_FontAsset>();
                            fb.Add(cjkFallback);
                            clone.fallbackFontAssetTable = fb;
                            clone.fallbackFontAssets = fb;
                            choice = clone;
                        }
                    }
                    catch (Exception ex) { MelonLogger.Warning($"[CoopNativeHud] attach CJK fallback failed: {ex.Message}"); }
                }
            }
        }
        if (choice == null)
        {
            foreach (TMP_FontAsset f in fonts)
            {
                string n = string.Empty;
                try { n = f.name ?? string.Empty; } catch { }
                if (n.IndexOf("Outline", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    choice = f;
                    break;
                }
            }
        }
        if (choice == null && fonts.Count > 0) choice = fonts[0];
        MelonLogger.Msg($"[CoopNativeHud] font mode={mode} choice={choice?.name ?? "null"}");
        return choice;
    }

    private void RunFontSelfCheck(TMP_FontAsset font)
    {
        var missing = new List<char>();
        try
        {
            foreach (char ch in CoopHudStrings.GetAllChineseSampleChars())
            {
                bool ok = false;
                try { ok = font.HasCharacter(ch, true); } catch { ok = false; }
                if (!ok) missing.Add(ch);
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopNativeHud] font self-check failed: {ex.Message}");
        }
        _missingCjkCount = missing.Count;
        _missingCjkChars = new string(missing.Distinct().OrderBy(c => c).ToArray());
        if (_missingCjkCount > 0)
            MelonLogger.Error($"[CoopNativeHud] missing_cjk_count={_missingCjkCount} chars=[{_missingCjkChars}]");
        else
            MelonLogger.Msg($"[CoopNativeHud] missing_cjk_count=0 checked={CoopHudStrings.GetAllChineseSampleChars().Count}");
        CoopDiagnosticsProbe.Record("ui", "missing_cjk_count", new
        {
            missing_cjk_count = _missingCjkCount,
            missing_cjk_chars = _missingCjkChars,
            font = _fontMode,
        });
    }

    private void BuildPartyToggle()
    {
        _partyToggleRoot = new GameObject("PartyPanelToggle");
        _partyToggleRoot.transform.SetParent(_topLeftLayer!.transform, false);
        RectTransform rt = EnsureRect(_partyToggleRoot);
        rt.anchorMin = new Vector2(0f, 1f);
        rt.anchorMax = new Vector2(0f, 1f);
        rt.pivot = new Vector2(0f, 1f);
        rt.anchoredPosition = new Vector2(PartyToggleX, PartyToggleY);
        rt.sizeDelta = new Vector2(PartyToggleWidth, PartyToggleHeight);
        _partyToggleBg = _partyToggleRoot.AddComponent<Image>();
        _partyToggleBg.color = new Color(0.1f, 0.08f, 0.07f, 0.72f);
        _partyToggleBg.raycastTarget = true;
        _partyToggleButton = _partyToggleRoot.AddComponent<Button>();
        _partyToggleButton.targetGraphic = _partyToggleBg;
        _partyToggleButton.onClick.AddListener((UnityAction)(() => TogglePartyPanel()));
        _partyToggleText = CreateStretchText("Text", _partyToggleRoot.transform, new Vector2(5f, 0f), new Vector2(-4f, 0f), 11f, new Color(0.98f, 0.92f, 0.78f, 1f), TextAlignmentOptions.MidlineLeft);
        _partyToggleText.text = CoopHudStrings.FormatPartyCollapsed(0, 0, 0, _resolvedLang, _partyPanelExpanded);
        _partyToggleRoot.SetActive(false);
    }

    private void BuildStatusBar()
    {
        _statusBarRoot = new GameObject("StatusBar");
        _statusBarRoot.transform.SetParent(_topCenterLayer!.transform, false);
        RectTransform rt = _statusBarRoot.AddComponent<RectTransform>();
        rt.anchorMin = new Vector2(0.5f, 1f);
        rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(0f, TopStatusY);
        rt.sizeDelta = new Vector2(640f, 26f);
        Image bg = _statusBarRoot.AddComponent<Image>();
        bg.color = new Color(0.09f, 0.07f, 0.06f, 0.72f);
        bg.raycastTarget = false;
        _statusText = CreateText("StatusText", _statusBarRoot.transform, new Vector2(0, 1), new Vector2(1, 0), new Vector2(0.5f, 0.5f), new Vector2(0, 0), new Vector2(-16, 0), 13f, new Color(0.98f, 0.92f, 0.78f, 1f), TextAlignmentOptions.Center);
        _statusNoticeText = CreateText("ToastText", _topCenterLayer.transform, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, TopToastY), new Vector2(620f, 24f), 13f, new Color(0.75f, 1f, 0.82f, 1f), TextAlignmentOptions.Center);
        ApplyOutline(_statusNoticeText, new Color32(18, 12, 10, 235));
        _toastText = _statusNoticeText;
        _toastText.gameObject.SetActive(false);
        _statusBarRoot.SetActive(false);
    }

    private TMP_Text CreateText(string name, Transform parent, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 anchoredPos, Vector2 size, float fontSize, Color color, TextAlignmentOptions alignment)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        RectTransform rt = go.AddComponent<RectTransform>();
        if (anchorMin == new Vector2(0, 1) && anchorMax == new Vector2(1, 0))
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(8f, 0f);
            rt.offsetMax = new Vector2(-8f, 0f);
        }
        else
        {
            rt.anchorMin = anchorMin;
            rt.anchorMax = anchorMax;
            rt.pivot = pivot;
            rt.anchoredPosition = anchoredPos;
            rt.sizeDelta = size;
        }
        TextMeshProUGUI text = go.AddComponent<TextMeshProUGUI>();
        if (_font != null) text.font = _font;
        text.fontSize = fontSize;
        text.alignment = alignment;
        text.color = color;
        text.raycastTarget = false;
        text.enableWordWrapping = false;
        text.overflowMode = TextOverflowModes.Ellipsis;
        text.text = string.Empty;
        return text;
    }

    private TMP_Text CreateStretchText(string name, Transform parent, Vector2 offsetMin, Vector2 offsetMax, float fontSize, Color color, TextAlignmentOptions alignment)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        RectTransform rt = go.AddComponent<RectTransform>();
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = offsetMin;
        rt.offsetMax = offsetMax;
        TextMeshProUGUI text = go.AddComponent<TextMeshProUGUI>();
        if (_font != null) text.font = _font;
        text.fontSize = fontSize;
        text.alignment = alignment;
        text.color = color;
        text.raycastTarget = false;
        text.enableWordWrapping = false;
        text.overflowMode = TextOverflowModes.Ellipsis;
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

    private Image CreateImage(string name, Transform parent, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot, Vector2 anchoredPos, Vector2 size, Color color, bool raycast)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        RectTransform rt = go.AddComponent<RectTransform>();
        rt.anchorMin = anchorMin;
        rt.anchorMax = anchorMax;
        rt.pivot = pivot;
        rt.anchoredPosition = anchoredPos;
        rt.sizeDelta = size;
        Image image = go.AddComponent<Image>();
        image.color = color;
        image.raycastTarget = raycast;
        return image;
    }

    private static Image CreateStretchImage(string name, Transform parent, Vector2 offsetMin, Vector2 offsetMax, Color color, bool raycast)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        RectTransform rt = go.AddComponent<RectTransform>();
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = offsetMin;
        rt.offsetMax = offsetMax;
        Image image = go.AddComponent<Image>();
        image.color = color;
        image.raycastTarget = raycast;
        return image;
    }

    private static RectTransform EnsureRect(GameObject go)
    {
        RectTransform rt = go.GetComponent<RectTransform>();
        if (rt == null) rt = go.AddComponent<RectTransform>();
        return rt;
    }

    private string FormatSlot(int orderIndex) => CoopHudStrings.FormatSlotLabel(orderIndex, _resolvedLang);

    private int GetOrderIndex(CoopSession session, int playerId)
    {
        IReadOnlyList<int> order = session.AttackOrder;
        for (int i = 0; i < order.Count; i++)
        {
            if (order[i] == playerId) return i;
        }
        return 0;
    }

    private string BuildPartyToggleSummary(CoopSession? session)
    {
        if (session == null) return CoopHudStrings.FormatPartyCollapsed(0, 0, 0, _resolvedLang, _partyPanelExpanded);
        int localId = session.LocalPlayerId.Value;
        LobbyStateMessage? lobby = session.LobbyState;
        int remoteId = 0;
        if (lobby?.Players != null)
        {
            foreach (LobbyPlayerInfo p in lobby.Players)
            {
                if (p.PlayerId != localId) { remoteId = p.PlayerId; break; }
            }
        }
        if (remoteId == 0)
        {
            foreach (int id in session.Teammates.Keys.OrderBy(id => id))
            {
                if (id != localId) { remoteId = id; break; }
            }
        }
        if (remoteId == 0) return CoopHudStrings.FormatPartyCollapsed(0, 0, 0, _resolvedLang, _partyPanelExpanded);
        session.Teammates.TryGetValue(remoteId, out TeammateStatusMessage? status);
        int hp = status?.Hp ?? 0;
        int maxHp = status?.MaxHp ?? 0;
        if (status?.IsDowned == true || session.DownedPlayerIds.Contains(remoteId)) hp = 0;
        return CoopHudStrings.FormatPartyCollapsed(remoteId, hp, maxHp, _resolvedLang, _partyPanelExpanded);
    }

    private void UpdatePartyCards(CoopSession session)
    {
        List<LobbyPlayerInfo> players = session.LobbyState?.Players != null
            ? new List<LobbyPlayerInfo>(session.LobbyState.Players)
            : new List<LobbyPlayerInfo>();
        int localId = session.LocalPlayerId.Value;
        if (players.Count == 0)
        {
            players.Add(new LobbyPlayerInfo(localId, $"P{localId}", session.LocalCharacter, false));
            foreach (int id in session.Teammates.Keys)
                if (id != localId) players.Add(new LobbyPlayerInfo(id, $"P{id}", "Cinder", false));
        }
        var remotePlayers = players.Where(p => p.PlayerId != localId).OrderBy(p => p.PlayerId).ToList();

        if (_partyToggleRoot != null)
        {
            bool showToggle = remotePlayers.Count > 0;
            _partyToggleRoot.SetActive(showToggle);
            if (showToggle && _partyToggleText != null)
                _partyToggleText.text = BuildPartyToggleSummary(session);
        }

        var activeIds = new HashSet<int>(remotePlayers.Select(p => p.PlayerId));
        foreach (int id in _cards.Keys.ToList())
        {
            if (!activeIds.Contains(id))
            {
                UnityEngine.Object.Destroy(_cards[id].Root);
                _cards.Remove(id);
            }
        }

        int visibleIndex = 0;
        foreach (LobbyPlayerInfo player in remotePlayers)
        {
            if (!_cards.TryGetValue(player.PlayerId, out CardWidget? widget) || widget == null)
            {
                widget = CreateCard(player.PlayerId);
                _cards[player.PlayerId] = widget;
            }
            widget.Root.SetActive(_partyPanelExpanded);
            RectTransform rt = widget.Root.GetComponent<RectTransform>();
            if (rt != null)
                rt.anchoredPosition = new Vector2(PartyCardX, PartyCardY - visibleIndex * (PartyCardHeight + PartyCardGap));
            visibleIndex++;
            if (!_partyPanelExpanded) continue;

            string charName = player.CharacterName ?? "Cinder";
            if (widget.LastChar != charName)
            {
                widget.LastChar = charName;
                Sprite? token = TryResolveCharacterSprite(charName);
                if (token != null)
                {
                    widget.Badge.sprite = token;
                    widget.Badge.color = Color.white;
                    widget.BadgeText.text = string.Empty;
                }
                else
                {
                    widget.Badge.sprite = null;
                    Player.CharacterName parsed = Player.CharacterName.Cinder;
                    Enum.TryParse(charName, true, out parsed);
                    widget.Badge.color = CharacterColor(parsed);
                    widget.BadgeText.text = string.IsNullOrEmpty(charName) ? "?" : charName.Substring(0, 1).ToUpperInvariant();
                }
            }

            string label = CoopHudStrings.FormatCardTitle(player.PlayerId, charName, false, _resolvedLang);
            if (widget.LastName != label)
            {
                widget.LastName = label;
                widget.NameText.text = label;
            }

            TeammateStatusMessage? status = null;
            session.Teammates.TryGetValue(player.PlayerId, out status);
            int hp = status?.Hp ?? 0;
            int maxHp = status?.MaxHp ?? 0;
            int block = status?.Block ?? 0;
            bool downed = status?.IsDowned == true || session.DownedPlayerIds.Contains(player.PlayerId);
            if (downed) hp = 0;

            float ratio = maxHp > 0 ? Math.Max(0f, Math.Min(1f, (float)hp / maxHp)) : 0f;
            widget.HpFill.rectTransform.sizeDelta = new Vector2(170f * ratio, 5f);
            float shieldRatio = maxHp > 0 ? Math.Max(0f, Math.Min(1f, (float)block / Math.Max(1, maxHp))) : 0f;
            if (block > 0) shieldRatio = Math.Max(shieldRatio, Math.Min(1f, block * 0.08f));
            widget.ShieldFill.rectTransform.sizeDelta = new Vector2(170f * shieldRatio, 3f);
            widget.HpText.text = CoopHudStrings.FormatCardHp(hp, maxHp, block, _resolvedLang);

            int energy = status?.Energy ?? 0;
            int hand = status?.HandCount ?? 0;
            int board = status?.BoardCount ?? 0;
            int slot = GetOrderIndex(session, player.PlayerId);
            widget.BattleText.text = CoopHudStrings.FormatCardBattle(energy, hand, board, slot, _resolvedLang);

            (string badge, Color badgeColor) = ResolveStatusBadge(session, player.PlayerId, localId, status, downed);
            widget.StatusText.text = badge;
            widget.StatusText.color = badgeColor;
            widget.StatusText.fontSize = badge.Length > 10 ? 7.5f : 9f;
            if (widget.BoardText != null) widget.BoardText.text = CoopHudStrings.BoardButton(_resolvedLang);

            bool giftTarget = _controller.TeammateVisual.GiftHighlightActive;
            widget.Bg.raycastTarget = giftTarget;
            widget.Button.enabled = giftTarget;
            widget.GiftText.text = giftTarget ? CoopHudStrings.GiftHint(_resolvedLang) : string.Empty;
            widget.GiftText.color = new Color(0.55f, 0.95f, 1f, 1f);
            widget.Bg.color = giftTarget
                ? Color.Lerp(new Color(0.16f, 0.11f, 0.08f, 0.84f), new Color(0.2f, 0.48f, 0.5f, 0.9f), 0.5f + 0.35f * (float)Math.Sin(Time.time * 6f))
                : new Color(0.16f, 0.11f, 0.08f, 0.82f);
        }
    }

    private (string Text, Color Color) ResolveStatusBadge(
        CoopSession session,
        int playerId,
        int localId,
        TeammateStatusMessage? status,
        bool downed)
    {
        if (session.DisconnectedPlayerIds.Contains(playerId) || (!session.RemoteConnected && playerId != localId && session.State != CoopSessionState.Lobby && session.State != CoopSessionState.Disconnected))
            return session.DisconnectedPlayerIds.Contains(playerId)
                ? (CoopHudStrings.RejoinBadge(_resolvedLang), new Color(0.45f, 0.75f, 1f))
                : (CoopHudStrings.OfflineBadge(_resolvedLang), new Color(0.65f, 0.65f, 0.65f));
        if (downed) return (CoopHudStrings.DownedBadge(_resolvedLang), new Color(1f, 0.4f, 0.4f));
        CoopRunAdapter? run = _controller.RunAdapter;
        if (run != null && run.NodeBarrierWaiting)
        {
            if (run.NodeWaitingPlayers.Contains(playerId)) return (CoopHudStrings.FormatWaitBadge(run.NodeBarrierType, _resolvedLang), new Color(1f, 0.82f, 0.35f));
            if (run.NodeReadyPlayers.Contains(playerId)) return (CoopHudStrings.ReadyBadge(_resolvedLang), new Color(0.45f, 0.95f, 0.55f));
        }
        if (status?.IsReady == true || (playerId == localId && _controller.BattleAdapter?.LocalReady == true))
            return (CoopHudStrings.ReadyBadge(_resolvedLang), new Color(0.45f, 0.95f, 0.55f));
        if (session.State == CoopSessionState.Lobby && session.LobbyState?.Players != null)
        {
            foreach (LobbyPlayerInfo p in session.LobbyState.Players)
            {
                if (p.PlayerId == playerId && p.Ready) return (CoopHudStrings.ReadyBadge(_resolvedLang), new Color(0.45f, 0.95f, 0.55f));
            }
        }
        return (string.Empty, Color.white);
    }

    private CardWidget CreateCard(int playerId)
    {
        var root = new GameObject($"CoopCard_P{playerId}");
        root.transform.SetParent(_topLeftLayer!.transform, false);
        RectTransform rt = EnsureRect(root);
        rt.anchorMin = new Vector2(0f, 1f);
        rt.anchorMax = new Vector2(0f, 1f);
        rt.pivot = new Vector2(0f, 1f);
        rt.anchoredPosition = new Vector2(PartyCardX, PartyCardY);
        rt.sizeDelta = new Vector2(PartyCardWidth, PartyCardHeight);

        Image bg = root.AddComponent<Image>();
        bg.color = new Color(0.16f, 0.11f, 0.08f, 0.82f);
        bg.raycastTarget = true;
        Button button = root.AddComponent<Button>();
        button.targetGraphic = bg;
        int capturedId = playerId;
        button.onClick.AddListener((UnityAction)(() => OnCardClicked(capturedId)));

        // 细描边（非交互）
        CreateImage("TopBorder", root.transform, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0.5f, 1f), Vector2.zero, new Vector2(0f, 2f), new Color(0.72f, 0.55f, 0.25f, 0.85f), false);
        CreateImage("BottomBorder", root.transform, new Vector2(0, 0), new Vector2(1, 0), new Vector2(0.5f, 0f), Vector2.zero, new Vector2(0f, 2f), new Color(0.72f, 0.55f, 0.25f, 0.85f), false);
        CreateImage("LeftBorder", root.transform, new Vector2(0, 0), new Vector2(0, 1), new Vector2(0f, 0.5f), Vector2.zero, new Vector2(2f, 0f), new Color(0.72f, 0.55f, 0.25f, 0.85f), false);
        CreateImage("RightBorder", root.transform, new Vector2(1, 0), new Vector2(1, 1), new Vector2(1f, 0.5f), Vector2.zero, new Vector2(2f, 0f), new Color(0.72f, 0.55f, 0.25f, 0.85f), false);

        Image badge = CreateImage("Badge", root.transform, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1), new Vector2(6f, -5f), new Vector2(22f, 22f), new Color(0.35f, 0.3f, 0.25f, 1f), false);
        TMP_Text badgeText = CreateStretchText("BadgeText", badge.transform, Vector2.zero, Vector2.zero, 13f, Color.white, TextAlignmentOptions.Center);

        TMP_Text nameText = CreateText("Name", root.transform, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1), new Vector2(32f, -1f), new Vector2(90f, 16f), 12f, new Color(0.98f, 0.93f, 0.82f, 1f), TextAlignmentOptions.MidlineLeft);
        TMP_Text statusText = CreateText("Status", root.transform, new Vector2(1, 1), new Vector2(1, 1), new Vector2(1, 1), new Vector2(-6f, -1f), new Vector2(76f, 16f), 9f, Color.white, TextAlignmentOptions.MidlineRight);

        Image hpBg = CreateImage("HpBarBg", root.transform, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1), new Vector2(32f, -18f), new Vector2(170f, 5f), new Color(0.1f, 0.08f, 0.07f, 0.95f), false);
        Image hpFill = CreateImage("HpFill", hpBg.transform, new Vector2(0, 0), new Vector2(0, 0), new Vector2(0, 0), Vector2.zero, new Vector2(170f, 5f), new Color(0.86f, 0.27f, 0.24f, 1f), false);
        Image shieldFill = CreateImage("ShieldFill", hpBg.transform, new Vector2(0, 0), new Vector2(0, 0), new Vector2(0, 0), new Vector2(0f, 2f), new Vector2(0f, 3f), new Color(0.3f, 0.78f, 0.95f, 0.95f), false);
        TMP_Text hpText = CreateText("HpText", root.transform, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1), new Vector2(32f, -24f), new Vector2(174f, 13f), 10f, new Color(0.92f, 0.88f, 0.8f, 1f), TextAlignmentOptions.MidlineLeft);
        TMP_Text battleText = CreateText("BattleText", root.transform, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1), new Vector2(6f, -38f), new Vector2(146f, 12f), 9f, new Color(0.78f, 0.85f, 0.92f, 1f), TextAlignmentOptions.MidlineLeft);
        TMP_Text giftText = CreateText("GiftText", root.transform, new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1), new Vector2(6f, -50f), new Vector2(200f, 12f), 9f, new Color(0.55f, 0.95f, 1f, 1f), TextAlignmentOptions.MidlineLeft);

        var boardGo = new GameObject("BoardButton");
        boardGo.transform.SetParent(root.transform, false);
        RectTransform boardRt = EnsureRect(boardGo);
        boardRt.anchorMin = new Vector2(1f, 1f);
        boardRt.anchorMax = new Vector2(1f, 1f);
        boardRt.pivot = new Vector2(1f, 1f);
        boardRt.anchoredPosition = new Vector2(-6f, -35f);
        boardRt.sizeDelta = new Vector2(56f, 16f);
        Image boardImg = boardGo.AddComponent<Image>();
        boardImg.color = new Color(0.24f, 0.18f, 0.12f, 0.92f);
        boardImg.raycastTarget = true;
        Button boardButton = boardGo.AddComponent<Button>();
        boardButton.targetGraphic = boardImg;
        boardButton.onClick.AddListener((UnityAction)(() => OnBoardButtonClicked(capturedId)));
        TMP_Text boardText = CreateStretchText("BoardText", boardGo.transform, Vector2.zero, Vector2.zero, 8.5f, new Color(0.9f, 0.97f, 1f, 1f), TextAlignmentOptions.Center);
        boardText.text = CoopHudStrings.BoardButton(_resolvedLang);
        // 小字号中文 fallback 行高较大，关闭垂直截断避免整行被省略
        try
        {
            hpText.overflowMode = TextOverflowModes.Overflow;
            battleText.overflowMode = TextOverflowModes.Overflow;
            giftText.overflowMode = TextOverflowModes.Overflow;
            statusText.overflowMode = TextOverflowModes.Overflow;
        }
        catch { }

        return new CardWidget
        {
            PlayerId = playerId,
            Root = root,
            Button = button,
            Bg = bg,
            Badge = badge,
            BadgeText = badgeText,
            NameText = nameText,
            StatusText = statusText,
            HpFill = hpFill,
            ShieldFill = shieldFill,
            HpText = hpText,
            BattleText = battleText,
            GiftText = giftText,
            BoardButton = boardButton,
            BoardText = boardText,
        };
    }

    private Sprite? TryResolveCharacterSprite(string charName)
    {
        if (_spriteCache.TryGetValue(charName, out Sprite? cached)) return cached;
        Sprite? result = null;
        try
        {
            Player.CharacterName parsed = Player.CharacterName.Cinder;
            if (Enum.TryParse(charName, true, out parsed))
            {
                BasePlayerData? data = SafeGameApi.GetPlayerDataForCharacter(parsed);
                if (data != null)
                {
                    if (data.tokenSprite != null && data.tokenSprite.Pointer != IntPtr.Zero) result = data.tokenSprite;
                    else if (data.unlockableSprite != null && data.unlockableSprite.Pointer != IntPtr.Zero) result = data.unlockableSprite;
                }
            }
        }
        catch { }
        _spriteCache[charName] = result;
        return result;
    }

    private static Color CharacterColor(Player.CharacterName character)
    {
        return character switch
        {
            Player.CharacterName.Cinder => new Color(0.78f, 0.35f, 0.25f, 1f),
            Player.CharacterName.Lisver => new Color(0.3f, 0.55f, 0.78f, 1f),
            Player.CharacterName.Nera => new Color(0.45f, 0.68f, 0.42f, 1f),
            Player.CharacterName.Mango => new Color(0.85f, 0.62f, 0.28f, 1f),
            _ => new Color(0.5f, 0.5f, 0.5f, 1f),
        };
    }

    private void OnCardClicked(int playerId)
    {
        CoopSession? session = _controller.Session;
        if (session == null || playerId == session.LocalPlayerId.Value) return;
        CoopTeammateVisualManager visual = _controller.TeammateVisual;
        if (!visual.GiftHighlightActive || visual.SelectedGiftHandIndex < 0) return;
        TryGiftSelectedTo(playerId);
    }

    private void OnBoardButtonClicked(int playerId)
    {
        BoardViewer.ToggleForPlayer(playerId);
    }

    private void OnAvatarHotZoneClicked(int playerId)
    {
        CoopTeammateVisualManager visual = _controller.TeammateVisual;
        if (!visual.GiftHighlightActive || visual.SelectedGiftHandIndex < 0) return;
        TryGiftSelectedTo(playerId);
    }

    private void TryGiftSelectedTo(int playerId)
    {
        CoopTeammateVisualManager visual = _controller.TeammateVisual;
        int handIndex = visual.SelectedGiftHandIndex;
        string diceType = visual.SelectedDiceType;
        int faceValue = visual.SelectedFaceValue;
        if (handIndex < 0) return;
        TriggerGiftToPlayer(playerId, handIndex, diceType, faceValue, out _);
    }

    private bool TriggerGiftToPlayer(int playerId, int handIndex, string diceType, int faceValue, out string message)
    {
        bool ok = _controller.TryGiftDiceFromUi(handIndex, playerId, out message);
        if (ok)
        {
            SafeGameApi.ClearSelectedHandDice();
            ShowToast(CoopHudStrings.GiftedToast(diceType, faceValue, playerId, _resolvedLang), true);
        }
        else if (!string.Equals(message, "duplicate_suppressed", StringComparison.Ordinal))
        {
            ShowToast(CoopHudStrings.GiftFailedToast(message, _resolvedLang), false);
        }
        return ok;
    }

    private void TryHandleGiftDragRelease()
    {
        try
        {
            if (BoardViewer.IsOpen) return;
            if (_controller.BattleAdapter == null || !_controller.BattleAdapter.IsInSelectDicePhase()) return;
            CoopTeammateVisualManager visual = _controller.TeammateVisual;
            if (!visual.TryGetGiftReleaseHand(out int handIndex, out string diceType, out int faceValue)) return;
            Vector2 mouse = Input.mousePosition;
            if (TryHandleGiftReleaseAt(mouse, handIndex, diceType, faceValue, out int playerId, out _))
            {
                CoopDiagnosticsProbe.Record("gift", "ui_drag_release", new
                {
                    flow = "native_hud",
                    hand_index = handIndex,
                    to_player_id = playerId,
                    ok = true,
                });
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopNativeHud] TryHandleGiftDragRelease failed: {ex.Message}");
        }
    }

    /// <summary>按屏幕坐标命中队友全身热区并触发赠骰，供拖拽松手与自动化验收共用。</summary>
    public bool TryHandleGiftReleaseAt(Vector2 screenPoint, int handIndex, string diceType, int faceValue, out int targetPlayerId, out string message)
    {
        targetPlayerId = 0;
        message = "no_hotzone_hit";
        if (BoardViewer.IsOpen) { message = "board_viewer_open"; return false; }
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
            foreach (KeyValuePair<int, HotZoneWidget> pair in _hotZones.OrderBy(p => p.Key))
            {
                HotZoneWidget zone = pair.Value;
                if (zone?.Root == null || !zone.Root.activeSelf) continue;
                RectTransform rt = EnsureRect(zone.Root);
                if (rt.Pointer == IntPtr.Zero) continue;
                if (!RectTransformUtility.RectangleContainsScreenPoint(rt, screenPoint, null)) continue;
                targetPlayerId = pair.Key;
                message = string.Empty;
                return TriggerGiftToPlayer(pair.Key, handIndex, diceType, faceValue, out message);
            }
            return false;
        }
        catch (Exception ex)
        {
            message = $"hit_test_failed: {ex.Message}";
            MelonLogger.Warning($"[CoopNativeHud] TryHandleGiftReleaseAt failed: {ex.Message}");
            return false;
        }
    }

    public List<Dictionary<string, object?>> BuildHotZoneScreenRects()
    {
        var list = new List<Dictionary<string, object?>>();
        try
        {
            foreach (KeyValuePair<int, HotZoneWidget> pair in _hotZones.OrderBy(p => p.Key))
            {
                HotZoneWidget zone = pair.Value;
                if (zone?.Root == null) continue;
                RectTransform rt = EnsureRect(zone.Root);
                if (rt.Pointer == IntPtr.Zero) continue;
                Rect rect = rt.rect;
                Vector3 world = rt.TransformPoint(new Vector3(rect.center.x, rect.center.y, 0f));
                Vector2 screen = RectTransformUtility.WorldToScreenPoint(null, world);
                list.Add(new Dictionary<string, object?>
                {
                    ["player_id"] = pair.Key,
                    ["screen_x"] = Math.Round(screen.x, 1),
                    ["screen_y"] = Math.Round(screen.y, 1),
                    ["width"] = Math.Round(rect.width * Math.Abs(rt.lossyScale.x), 1),
                    ["height"] = Math.Round(rect.height * Math.Abs(rt.lossyScale.y), 1),
                    ["active"] = zone.Root.activeSelf,
                });
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopNativeHud] BuildHotZoneScreenRects failed: {ex.Message}");
        }
        return list;
    }

    private void UpdateWorldWidgets(CoopSession session)
    {
        IReadOnlyList<TeammateAvatarSnapshot> snapshots = _controller.TeammateVisual.GetSnapshots();
        var activeIds = new HashSet<int>(snapshots.Select(s => s.PlayerId));
        foreach (int id in _worldWidgets.Keys.ToList())
        {
            if (!activeIds.Contains(id))
            {
                DestroyWorldWidget(_worldWidgets[id]);
                _worldWidgets.Remove(id);
            }
        }

        float scale = _canvas != null && _canvas.scaleFactor > 0f ? _canvas.scaleFactor : 1f;
        Sprite? nativeHeart = _controller.TeammateVisual.NativeHealthSprite;
        Sprite? nativeBlock = _controller.TeammateVisual.NativeBlockSprite;
        string langCode = HudLanguageResolved;
        foreach (TeammateAvatarSnapshot snap in snapshots)
        {
            if (!_worldWidgets.TryGetValue(snap.PlayerId, out WorldWidget? widget) || widget == null)
            {
                widget = CreateWorldWidget(snap.PlayerId);
                _worldWidgets[snap.PlayerId] = widget;
            }
            widget.HeadRoot.SetActive(!snap.HeadCanvasClone);
            widget.Root.SetActive(true);

            // 头顶原生红心/蓝盾位置与本地玩家红心对齐
            RectTransform headRt = widget.HeadRoot.GetComponent<RectTransform>();
            float headX = Mathf.Clamp(snap.HeadScreenX / scale, 36f, Screen.width / scale - 36f);
            float headY = Mathf.Clamp(snap.HeadScreenY / scale, 34f, Screen.height / scale - 36f);
            if (headRt != null)
                headRt.anchoredPosition = new Vector2(headX, headY);

            // 脚下紧凑名牌严格正对脚底居中
            RectTransform footRt = widget.Root.GetComponent<RectTransform>();
            float footX = Mathf.Clamp(snap.FootScreenX / scale, NameplateWidth / 2f, Screen.width / scale - NameplateWidth / 2f);
            float footY = Mathf.Clamp(snap.FootScreenY / scale - 4f, 46f, Screen.height / scale - 24f);
            if (footRt != null)
                footRt.anchoredPosition = new Vector2(footX, footY);

            // [棋盘]/[Board] 与 [换]/[Swap] 同处名牌底座内，仅战斗显示
            if (widget.BoardButtonRoot != null)
            {
                bool showBoardBtn = session.State == CoopSessionState.InBattle;
                widget.BoardButtonRoot.SetActive(showBoardBtn);
                if (widget.BoardButtonText != null)
                    widget.BoardButtonText.text = CoopHudStrings.BoardButton(_resolvedLang);
            }

            TeammateStatusMessage? status = null;
            session.Teammates.TryGetValue(snap.PlayerId, out status);
            int hp = status?.Hp ?? 0;
            int maxHp = status?.MaxHp ?? 0;
            int block = status?.Block ?? 0;
            bool downed = snap.IsDowned || status?.IsDowned == true || session.DownedPlayerIds.Contains(snap.PlayerId);
            if (downed) hp = 0;

            // 原生克隆红心倒地时用独立清晰标记提示，不显示旧自绘红心避免重复
            if (widget.DownedBadge != null && widget.DownedBadgeText != null)
            {
                bool showDownedBadge = snap.HeadCanvasClone && downed;
                widget.DownedBadge.SetActive(showDownedBadge);
                if (showDownedBadge)
                {
                    RectTransform drt = widget.DownedBadge.GetComponent<RectTransform>();
                    if (drt != null) drt.anchoredPosition = new Vector2(headX, Mathf.Max(18f, headY - 28f));
                    widget.DownedBadgeText.text = CoopHudStrings.FormatDownedHeadLabel(_resolvedLang);
                }
            }

            // 原生像素红心（缺失时退回紧凑红心色块）
            string heartKey = nativeHeart != null ? nativeHeart.name : "fallback";
            if (widget.LastHeartSprite != heartKey)
            {
                widget.LastHeartSprite = heartKey;
                try
                {
                    bool hasNativeHeart = nativeHeart != null && nativeHeart.Pointer != IntPtr.Zero;
                    if (hasNativeHeart)
                    {
                        widget.HeartImage.sprite = nativeHeart;
                        widget.HeartImage.color = Color.white;
                        widget.HeartImage.preserveAspect = true;
                    }
                    else
                    {
                        widget.HeartImage.sprite = null;
                        widget.HeartImage.color = new Color(0f, 0f, 0f, 0f);
                    }
                    widget.HeartImage.type = Image.Type.Simple;
                    if (widget.HeartBg != null)
                        widget.HeartBg.color = hasNativeHeart ? new Color(0f, 0f, 0f, 0f) : new Color(0.55f, 0.12f, 0.12f, 0.9f);
                }
                catch { }
            }

            string blockKey = (block > 0 && !downed && nativeBlock != null) ? nativeBlock.name : (block > 0 ? "fallback" : string.Empty);
            if (widget.LastBlockSprite != blockKey)
            {
                widget.LastBlockSprite = blockKey;
                try
                {
                    if (block > 0 && !downed)
                    {
                        if (nativeBlock != null && nativeBlock.Pointer != IntPtr.Zero)
                        {
                            widget.BlockImage.sprite = nativeBlock;
                            widget.BlockImage.color = Color.white;
                            widget.BlockImage.preserveAspect = true;
                        }
                        else
                        {
                            widget.BlockImage.sprite = null;
                            widget.BlockImage.color = new Color(0.3f, 0.72f, 0.95f, 1f);
                        }
                        widget.BlockImage.type = Image.Type.Simple;
                    }
                }
                catch { }
            }
            bool showBlock = block > 0 && !downed;
            widget.BlockImage.gameObject.SetActive(showBlock);
            widget.HeadBlockText.gameObject.SetActive(showBlock);
            if (widget.HeadHpText != null)
            {
                if (downed)
                {
                    widget.HeadHpText.text = CoopHudStrings.FormatDownedHeadLabel(_resolvedLang);
                    widget.HeadHpText.color = new Color(1f, 0.35f, 0.35f, 1f);
                    widget.HeadHpText.fontSize = 14f;
                }
                else
                {
                    widget.HeadHpText.text = CoopHudStrings.FormatHpHeadText(hp, _resolvedLang);
                    widget.HeadHpText.color = new Color(1f, 0.97f, 0.9f, 1f);
                    widget.HeadHpText.fontSize = 18f;
                }
            }
            if (showBlock && widget.HeadBlockText != null)
            {
                widget.HeadBlockText.text = block.ToString();
                widget.HeadBlockText.color = new Color(0.72f, 0.93f, 1f, 1f);
            }

            widget.NameText.text = CoopHudStrings.FormatWorldName(snap.CharacterName, snap.OrderIndex, _resolvedLang);
            widget.SwapText.text = CoopHudStrings.SwapButton(_resolvedLang);

            // 附着药水快捷条（SelectDice 阶段仅展示可支援药水）
            bool selectDice = _controller.BattleAdapter?.IsInSelectDicePhase() == true;
            List<LocalPotionSummary> supportPotions = new();
            if (selectDice)
            {
                try
                {
                    foreach (LocalPotionSummary p in SafeGameApi.ReadLocalPotions())
                    {
                        if (p.CanTargetTeammate && p.Effects != null && p.Effects.Count > 0)
                            supportPotions.Add(p);
                    }
                }
                catch { }
            }
            SupportablePotionCount += supportPotions.Count;

            // 战后附着匀血条
            bool donateAllowed = _controller.BattleAdapter?.IsPostBattleDonationAllowed == true;
            (int localHp, int _, int __) = _controller.GetLocalHealthSnapshot();
            bool canDonate = donateAllowed && localHp > 1 && maxHp > 0 && !downed && hp < maxHp;
            int evenAmount = 0;
            if (canDonate)
            {
                evenAmount = Math.Max(0, (localHp - hp) / 2);
                evenAmount = Math.Min(evenAmount, localHp - 1);
                evenAmount = Math.Min(evenAmount, Math.Max(0, maxHp - hp));
                if (evenAmount <= 0) canDonate = false;
            }
            if (donateAllowed && canDonate) DonateBarVisible = true;

            string potionKey = selectDice
                ? string.Join("|", supportPotions.Select(p => $"{p.Index}:{p.Title}:{p.BaseValue}:{BuildPotionSummary(p)}"))
                : string.Empty;
            string donateKey = canDonate ? $"{snap.PlayerId}:{localHp}:{hp}:{maxHp}:{evenAmount}" : string.Empty;
            if (widget.LangKey != langCode || widget.PotionKey != potionKey || widget.DonateKey != donateKey)
            {
                widget.LangKey = langCode;
                widget.PotionKey = potionKey;
                widget.DonateKey = donateKey;
                RebuildExtraButtons(widget, snap.PlayerId, supportPotions, canDonate, localHp, hp, maxHp, evenAmount);
            }
        }
    }

    private string BuildPotionSummary(LocalPotionSummary potion)
    {
        var effects = new List<(string Kind, int Amount, bool Full)>();
        foreach (DitdFramework.SupportEffectDto effect in potion.Effects)
        {
            switch (effect.Kind)
            {
                case DitdFramework.SupportEffectKind.Block: effects.Add(("Block", effect.Amount, false)); break;
                case DitdFramework.SupportEffectKind.Heal: effects.Add(("Heal", effect.Amount, false)); break;
                case DitdFramework.SupportEffectKind.HealFull: effects.Add(("HealFull", effect.Amount, true)); break;
                case DitdFramework.SupportEffectKind.Energy: effects.Add(("Energy", effect.Amount, false)); break;
                case DitdFramework.SupportEffectKind.DrawDice: effects.Add(("DrawDice", effect.Amount, false)); break;
                case DitdFramework.SupportEffectKind.AddPlayerModifier: effects.Add(("AddPlayerModifier", effect.Amount, false)); break;
            }
        }
        return CoopHudStrings.BuildPotionEffectSummary(effects, potion.Title, _resolvedLang);
    }

    private void RebuildExtraButtons(
        WorldWidget widget,
        int playerId,
        List<LocalPotionSummary> potions,
        bool canDonate,
        int localHp,
        int targetHp,
        int targetMaxHp,
        int evenAmount)
    {
        foreach (GameObject go in widget.ExtraButtons)
            UnityEngine.Object.Destroy(go);
        widget.ExtraButtons.Clear();

        var specs = new List<(string Name, string Label, float Width, Action OnClick)>();
        if (canDonate)
        {
            specs.Add(($"Donate+1_P{playerId}", CoopHudStrings.Plus1Button, 42f, () =>
            {
                try { _controller.RequestDonateHealth(playerId, 1); ShowToast(CoopHudStrings.DonatedToast(1, playerId, _resolvedLang), true); }
                catch (Exception ex) { ShowToast(CoopHudStrings.DonateFailedToast(ex.Message, _resolvedLang), false); }
            }));
            specs.Add(($"Donate+3_P{playerId}", CoopHudStrings.Plus3Button, 42f, () =>
            {
                try { _controller.RequestDonateHealth(playerId, 3); ShowToast(CoopHudStrings.DonatedToast(3, playerId, _resolvedLang), true); }
                catch (Exception ex) { ShowToast(CoopHudStrings.DonateFailedToast(ex.Message, _resolvedLang), false); }
            }));
            int even = evenAmount;
            specs.Add(($"DonateEven_P{playerId}", CoopHudStrings.EvenButton(_resolvedLang), 50f, () =>
            {
                try { _controller.RequestDonateHealth(playerId, even); ShowToast(CoopHudStrings.DonatedToast(even, playerId, _resolvedLang), true); }
                catch (Exception ex) { ShowToast(CoopHudStrings.DonateFailedToast(ex.Message, _resolvedLang), false); }
            }));
        }
        foreach (LocalPotionSummary potion in potions.Take(3))
        {
            LocalPotionSummary captured = potion;
            string label = $"[{potion.Title}:{BuildPotionSummary(potion)}]";
            specs.Add(($"Potion_{potion.Index}_P{playerId}", label, 112f, () =>
            {
                bool ok = _controller.TryUseSupportPotionFromUi(captured.Index, playerId, out string message);
                ShowToast(ok ? CoopHudStrings.UsedPotionToast(captured.Title, playerId, _resolvedLang) : CoopHudStrings.PotionFailedToast(message, _resolvedLang), ok);
            }));
        }
        if (specs.Count == 0) return;

        float gap = 4f;
        float totalWidth = specs.Sum(s => s.Width) + gap * Math.Max(0, specs.Count - 1);
        float x = -totalWidth / 2f;
        foreach (var spec in specs)
        {
            CreateExtraButton(widget, spec.Name, spec.Label, x, spec.Width, spec.OnClick);
            x += spec.Width + gap;
        }
    }

    private void CreateExtraButton(WorldWidget widget, string name, string label, float x, float width, Action onClick)
    {
        var go = new GameObject(name);
        go.transform.SetParent(widget.ExtraRow.transform, false);
        RectTransform rt = EnsureRect(go);
        rt.anchorMin = new Vector2(0.5f, 1f);
        rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0f, 1f);
        rt.anchoredPosition = new Vector2(x, 0f);
        rt.sizeDelta = new Vector2(width, 20f);
        Image img = go.AddComponent<Image>();
        img.color = new Color(0.22f, 0.17f, 0.12f, 0.9f);
        img.raycastTarget = true;
        Button button = go.AddComponent<Button>();
        button.targetGraphic = img;
        button.onClick.AddListener((UnityAction)(() => onClick()));
        TMP_Text text = CreateStretchText("Text", go.transform, Vector2.zero, Vector2.zero, 9f, new Color(0.98f, 0.92f, 0.78f, 1f), TextAlignmentOptions.Center);
        text.text = label;
        widget.ExtraButtons.Add(go);
    }

    private WorldWidget CreateWorldWidget(int playerId)
    {
        // 头顶红心/蓝盾组件（无黑底长条）
        var headRoot = new GameObject($"CoopHeadHud_P{playerId}");
        headRoot.transform.SetParent(_worldLayer!.transform, false);
        RectTransform headRt = EnsureRect(headRoot);
        headRt.anchorMin = new Vector2(0f, 0f);
        headRt.anchorMax = new Vector2(0f, 0f);
        headRt.pivot = new Vector2(0.5f, 0.5f);
        headRt.anchoredPosition = Vector2.zero;
        headRt.sizeDelta = new Vector2(150f, 36f);

        Image heartBg = CreateImage("HeartBg", headRoot.transform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, 0f), new Vector2(30f, 28f), new Color(0.55f, 0.12f, 0.12f, 0.9f), false);
        heartBg.rectTransform.anchorMin = new Vector2(0.5f, 0.5f);
        heartBg.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
        heartBg.rectTransform.pivot = new Vector2(0.5f, 0.5f);
        Image heartImage = CreateImage("Heart", heartBg.transform, new Vector2(0f, 0f), new Vector2(1f, 1f), new Vector2(0.5f, 0.5f), Vector2.zero, Vector2.zero, Color.white, false);
        heartImage.rectTransform.anchorMin = Vector2.zero;
        heartImage.rectTransform.anchorMax = Vector2.one;
        heartImage.rectTransform.offsetMin = Vector2.zero;
        heartImage.rectTransform.offsetMax = Vector2.zero;
        heartImage.preserveAspect = true;

        TMP_Text headHpText = CreateText("HeadHpText", headRoot.transform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, 0.5f), new Vector2(14f, 0f), new Vector2(84f, 26f), 18f, new Color(1f, 0.97f, 0.9f, 1f), TextAlignmentOptions.MidlineLeft);
        ApplyOutline(headHpText, new Color32(18, 12, 10, 245), 0.22f);

        Image blockImage = CreateImage("Block", headRoot.transform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(-36f, 0f), new Vector2(26f, 24f), new Color(0.3f, 0.72f, 0.95f, 1f), false);
        blockImage.preserveAspect = true;
        blockImage.gameObject.SetActive(false);
        TMP_Text headBlockText = CreateText("HeadBlockText", headRoot.transform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(1f, 0.5f), new Vector2(-50f, 0f), new Vector2(30f, 24f), 14f, new Color(0.72f, 0.93f, 1f, 1f), TextAlignmentOptions.MidlineRight);
        ApplyOutline(headBlockText, new Color32(14, 20, 30, 245), 0.2f);
        headBlockText.gameObject.SetActive(false);

        // 脚下统一暖深棕金边名牌（160x22：姓名 + [换] + [棋盘] 同一底座）
        var footRoot = new GameObject($"CoopNameplate_P{playerId}");
        footRoot.transform.SetParent(_worldLayer.transform, false);
        RectTransform footRt = EnsureRect(footRoot);
        footRt.anchorMin = new Vector2(0f, 0f);
        footRt.anchorMax = new Vector2(0f, 0f);
        footRt.pivot = new Vector2(0.5f, 1f);
        footRt.anchoredPosition = Vector2.zero;
        footRt.sizeDelta = new Vector2(NameplateWidth, NameplateHeight);

        Image footBg = CreateStretchImage("Bg", footRoot.transform, Vector2.zero, Vector2.zero, new Color(0.12f, 0.09f, 0.07f, 0.74f), false);
        footBg.rectTransform.anchorMin = Vector2.zero;
        footBg.rectTransform.anchorMax = Vector2.one;
        footBg.rectTransform.offsetMin = Vector2.zero;
        footBg.rectTransform.offsetMax = Vector2.zero;
        Color goldBorder = new Color(0.58f, 0.43f, 0.18f, 0.88f);
        CreateImage("TopBorder", footRoot.transform, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0.5f, 1f), Vector2.zero, new Vector2(0f, 1f), goldBorder, false);
        CreateImage("BottomBorder", footRoot.transform, new Vector2(0, 0), new Vector2(1, 0), new Vector2(0.5f, 0f), Vector2.zero, new Vector2(0f, 1f), goldBorder, false);
        CreateImage("LeftBorder", footRoot.transform, new Vector2(0, 0), new Vector2(0, 1), new Vector2(0f, 0.5f), Vector2.zero, new Vector2(1f, 0f), goldBorder, false);
        CreateImage("RightBorder", footRoot.transform, new Vector2(1, 0), new Vector2(1, 1), new Vector2(1f, 0.5f), Vector2.zero, new Vector2(1f, 0f), goldBorder, false);

        float nameRightInset = 2f + NameplateBoardWidth + 2f + NameplateSwapWidth + 2f;
        TMP_Text nameText = CreateText("Name", footRoot.transform, new Vector2(0f, 0f), new Vector2(1f, 1f), new Vector2(0f, 0.5f), new Vector2(0f, 0f), new Vector2(-nameRightInset, 0f), 9.5f, new Color(0.98f, 0.93f, 0.82f, 1f), TextAlignmentOptions.MidlineLeft);
        nameText.rectTransform.anchorMin = Vector2.zero;
        nameText.rectTransform.anchorMax = Vector2.one;
        nameText.rectTransform.offsetMin = new Vector2(4f, 0f);
        nameText.rectTransform.offsetMax = new Vector2(-nameRightInset, 0f);

        var swapGo = new GameObject("SwapButton");
        swapGo.transform.SetParent(footRoot.transform, false);
        RectTransform swapRt = EnsureRect(swapGo);
        swapRt.anchorMin = new Vector2(1f, 0.5f);
        swapRt.anchorMax = new Vector2(1f, 0.5f);
        swapRt.pivot = new Vector2(1f, 0.5f);
        swapRt.anchoredPosition = new Vector2(-(2f + NameplateBoardWidth + 2f), 0f);
        swapRt.sizeDelta = new Vector2(NameplateSwapWidth, 17f);
        Image swapImg = swapGo.AddComponent<Image>();
        swapImg.color = new Color(0.24f, 0.18f, 0.12f, 0.95f);
        swapImg.raycastTarget = true;
        Button swapButton = swapGo.AddComponent<Button>();
        swapButton.targetGraphic = swapImg;
        try
        {
            ColorBlock colors = swapButton.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(1.35f, 1.2f, 0.85f, 1f);
            colors.pressedColor = new Color(1.5f, 1.35f, 0.9f, 1f);
            swapButton.colors = colors;
        }
        catch { }
        int capturedId = playerId;
        swapButton.onClick.AddListener((UnityAction)(() => OnSwapClicked(capturedId)));
        TMP_Text swapText = CreateStretchText("SwapText", swapGo.transform, Vector2.zero, Vector2.zero, 9f, new Color(0.98f, 0.9f, 0.72f, 1f), TextAlignmentOptions.Center);
        swapText.text = CoopHudStrings.SwapButton(_resolvedLang);

        var extraRow = new GameObject("ExtraRow");
        extraRow.transform.SetParent(footRoot.transform, false);
        RectTransform extraRt = EnsureRect(extraRow);
        extraRt.anchorMin = new Vector2(0.5f, 0f);
        extraRt.anchorMax = new Vector2(0.5f, 0f);
        extraRt.pivot = new Vector2(0.5f, 1f);
        extraRt.anchoredPosition = new Vector2(0f, -2f);
        extraRt.sizeDelta = new Vector2(260f, 22f);

        var downedGo = new GameObject($"CoopDownedBadge_P{playerId}");
        downedGo.transform.SetParent(_worldLayer.transform, false);
        RectTransform downedRt = EnsureRect(downedGo);
        downedRt.anchorMin = new Vector2(0f, 0f);
        downedRt.anchorMax = new Vector2(0f, 0f);
        downedRt.pivot = new Vector2(0.5f, 0.5f);
        downedRt.anchoredPosition = Vector2.zero;
        downedRt.sizeDelta = new Vector2(92f, 20f);
        TMP_Text downedText = CreateText("Text", downedGo.transform, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(92f, 20f), 13f, new Color(1f, 0.38f, 0.38f, 1f), TextAlignmentOptions.Center);
        downedText.rectTransform.anchorMin = Vector2.zero;
        downedText.rectTransform.anchorMax = Vector2.one;
        downedText.rectTransform.offsetMin = Vector2.zero;
        downedText.rectTransform.offsetMax = Vector2.zero;
        ApplyOutline(downedText, new Color32(18, 12, 10, 245), 0.2f);
        downedGo.SetActive(false);

        var boardBtnGo = new GameObject($"CoopBoardBtn_P{playerId}");
        boardBtnGo.transform.SetParent(footRoot.transform, false);
        RectTransform boardBtnRt = EnsureRect(boardBtnGo);
        boardBtnRt.anchorMin = new Vector2(1f, 0.5f);
        boardBtnRt.anchorMax = new Vector2(1f, 0.5f);
        boardBtnRt.pivot = new Vector2(1f, 0.5f);
        boardBtnRt.anchoredPosition = new Vector2(-2f, 0f);
        boardBtnRt.sizeDelta = new Vector2(NameplateBoardWidth, 17f);
        Image boardBtnImg = boardBtnGo.AddComponent<Image>();
        boardBtnImg.color = new Color(0.24f, 0.18f, 0.12f, 0.95f);
        boardBtnImg.raycastTarget = true;
        Button boardBtn = boardBtnGo.AddComponent<Button>();
        boardBtn.targetGraphic = boardBtnImg;
        boardBtn.onClick.AddListener((UnityAction)(() => OnBoardButtonClicked(capturedId)));
        TMP_Text boardBtnText = CreateStretchText("BoardText", boardBtnGo.transform, Vector2.zero, Vector2.zero, 8.5f, new Color(0.9f, 0.97f, 1f, 1f), TextAlignmentOptions.Center);
        boardBtnText.text = CoopHudStrings.BoardButton(_resolvedLang);

        return new WorldWidget
        {
            PlayerId = playerId,
            HeadRoot = headRoot,
            HeartImage = heartImage,
            HeartBg = heartBg,
            HeadHpText = headHpText,
            BlockImage = blockImage,
            HeadBlockText = headBlockText,
            Root = footRoot,
            FootBg = footBg,
            NameText = nameText,
            SwapButton = swapButton,
            SwapImage = swapImg,
            SwapText = swapText,
            DownedBadge = downedGo,
            DownedBadgeText = downedText,
            BoardButtonRoot = boardBtnGo,
            BoardButton = boardBtn,
            BoardButtonText = boardBtnText,
            ExtraRow = extraRow,
        };
    }

    private void DestroyWorldWidget(WorldWidget widget)
    {
        try { if (widget.HeadRoot != null) UnityEngine.Object.Destroy(widget.HeadRoot); } catch { }
        // BoardButtonRoot 已作为名牌子物体随 Root 一并销毁
        try { if (widget.Root != null) UnityEngine.Object.Destroy(widget.Root); } catch { }
        try { if (widget.DownedBadge != null) UnityEngine.Object.Destroy(widget.DownedBadge); } catch { }
    }

    private void OnSwapClicked(int playerId)
    {
        CoopSession? session = _controller.Session;
        if (session == null) return;
        bool ok = _controller.RequestAttackOrderSwap();
        if (ok)
            _controller.TeammateVisual.Update();
        ShowToast(ok ? CoopHudStrings.SwapRequestedToast(_resolvedLang) : CoopHudStrings.SwapUnavailableToast(_resolvedLang), ok);
    }

    private void UpdateHotZones(CoopSession session)
    {
        IReadOnlyList<TeammateAvatarSnapshot> snapshots = _controller.TeammateVisual.GetSnapshots();
        bool highlight = _controller.TeammateVisual.GiftHighlightActive;
        var activeIds = new HashSet<int>(snapshots.Select(s => s.PlayerId));
        foreach (int id in _hotZones.Keys.ToList())
        {
            if (!activeIds.Contains(id))
            {
                UnityEngine.Object.Destroy(_hotZones[id].Root);
                _hotZones.Remove(id);
            }
        }
        GiftHighlightVisibleCount = 0;
        float pulse = 0.55f + 0.45f * (float)Math.Sin(Time.time * 6f);
        Color borderColor = Color.Lerp(new Color(0.3f, 0.9f, 1f, 0.95f), new Color(1f, 0.82f, 0.35f, 0.95f), pulse);
        float scale = _canvas != null && _canvas.scaleFactor > 0f ? _canvas.scaleFactor : 1f;

        foreach (TeammateAvatarSnapshot snap in snapshots)
        {
            if (!_hotZones.TryGetValue(snap.PlayerId, out HotZoneWidget? zone) || zone == null)
            {
                zone = CreateHotZone(snap.PlayerId);
                _hotZones[snap.PlayerId] = zone;
            }
            bool show = highlight && snap.OnScreen;
            zone.Root.SetActive(show);
            if (!show) continue;
            GiftHighlightVisibleCount++;
            RectTransform rt = zone.Root.GetComponent<RectTransform>();
            float cx = Mathf.Clamp(snap.BodyScreenX / scale, HotZoneWidth / 2f, Screen.width / scale - HotZoneWidth / 2f);
            float cy = Mathf.Clamp(snap.BodyScreenY / scale, HotZoneHeight / 2f, Screen.height / scale - HotZoneHeight / 2f);
            if (rt != null)
                rt.anchoredPosition = new Vector2(cx, cy);
            zone.Fill.color = new Color(0.2f, 0.85f, 0.95f, 0.07f + 0.07f * pulse);
            foreach (Image border in zone.Borders)
            {
                if (border != null) border.color = borderColor;
            }
            zone.Hint.text = CoopHudStrings.GiftHint(_resolvedLang);
            zone.Hint.color = borderColor;
        }
    }

    private HotZoneWidget CreateHotZone(int playerId)
    {
        var root = new GameObject($"CoopGiftHotZone_P{playerId}");
        root.transform.SetParent(_hotZoneLayer!.transform, false);
        RectTransform rt = EnsureRect(root);
        rt.anchorMin = new Vector2(0f, 0f);
        rt.anchorMax = new Vector2(0f, 0f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = new Vector2(HotZoneWidth, HotZoneHeight);

        Image fill = root.AddComponent<Image>();
        fill.color = new Color(0.2f, 0.85f, 0.95f, 0.08f);
        fill.raycastTarget = true;
        Button button = root.AddComponent<Button>();
        button.targetGraphic = fill;
        int capturedId = playerId;
        button.onClick.AddListener((UnityAction)(() => OnAvatarHotZoneClicked(capturedId)));

        Image top = CreateImage("Top", root.transform, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0.5f, 1f), Vector2.zero, new Vector2(0f, 2f), Color.cyan, false);
        Image bottom = CreateImage("Bottom", root.transform, new Vector2(0, 0), new Vector2(1, 0), new Vector2(0.5f, 0f), Vector2.zero, new Vector2(0f, 2f), Color.cyan, false);
        Image left = CreateImage("Left", root.transform, new Vector2(0, 0), new Vector2(0, 1), new Vector2(0f, 0.5f), Vector2.zero, new Vector2(2f, 0f), Color.cyan, false);
        Image right = CreateImage("Right", root.transform, new Vector2(1, 0), new Vector2(1, 1), new Vector2(1f, 0.5f), Vector2.zero, new Vector2(2f, 0f), Color.cyan, false);
        TMP_Text hint = CreateText("Hint", root.transform, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0.5f, 1f), new Vector2(0f, -6f), new Vector2(0f, 18f), 11f, Color.cyan, TextAlignmentOptions.Center);
        hint.rectTransform.anchorMin = new Vector2(0f, 1f);
        hint.rectTransform.anchorMax = new Vector2(1f, 1f);
        hint.rectTransform.pivot = new Vector2(0.5f, 1f);
        hint.rectTransform.anchoredPosition = new Vector2(0f, -6f);
        hint.rectTransform.sizeDelta = new Vector2(0f, 18f);
        ApplyOutline(hint, new Color32(18, 12, 10, 235), 0.16f);

        return new HotZoneWidget
        {
            PlayerId = playerId,
            Root = root,
            Fill = fill,
            Borders = new[] { top, bottom, left, right },
            Hint = hint,
        };
    }

    private void UpdateTopStatus(CoopSession session)
    {
        string message = BuildTopStatusMessage(session);
        if (_statusBarRoot == null || _statusText == null) return;
        if (string.IsNullOrWhiteSpace(message))
        {
            _statusBarRoot.SetActive(false);
            return;
        }
        _statusBarRoot.SetActive(true);
        _statusText.text = message;
    }

    private string BuildTopStatusMessage(CoopSession session)
    {
        if (session.DisconnectedPlayerIds.Count > 0)
        {
            string who = string.Join(",", session.DisconnectedPlayerIds.Select(id => "P" + id));
            string charName = string.Empty;
            if (session.LobbyState?.Players != null)
            {
                foreach (LobbyPlayerInfo p in session.LobbyState.Players)
                {
                    if (session.DisconnectedPlayerIds.Contains(p.PlayerId))
                    {
                        charName = p.CharacterName;
                        break;
                    }
                }
            }
            return CoopHudStrings.TopDisconnected(who, charName, _resolvedLang);
        }
        if (!session.IsHost && session.State != CoopSessionState.Lobby && !session.RemoteConnected)
            return CoopHudStrings.TopLocalDisconnected(_resolvedLang);
        string notice = _controller.RunAdapter?.StatusNotice ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(notice))
            return CoopHudStrings.LocalizeStatusNotice(notice, _resolvedLang);
        CoopBattleAdapter? battle = _controller.BattleAdapter;
        if (session.State == CoopSessionState.InBattle && battle != null)
        {
            if (battle.IsLocalDowned) return CoopHudStrings.TopDowned(_resolvedLang);
            if (battle.LocalReady) return CoopHudStrings.TopWaitingTeammateTurn(_resolvedLang);
            if (battle.WaitingEndTurnBarrier) return CoopHudStrings.TopWaitingTurnResolution(_resolvedLang);
        }
        return string.Empty;
    }

    private void UpdateToast()
    {
        if (_toastText == null) return;
        if (Time.time >= _toastUntil)
        {
            if (_toastText.gameObject.activeSelf) _toastText.gameObject.SetActive(false);
        }
    }

    private void DestroyUiObjects()
    {
        try { _boardViewer?.Dispose(); } catch { }
        _boardViewer = null;
        foreach (CardWidget card in _cards.Values) { try { UnityEngine.Object.Destroy(card.Root); } catch { } }
        foreach (WorldWidget w in _worldWidgets.Values) { DestroyWorldWidget(w); }
        foreach (HotZoneWidget z in _hotZones.Values) { try { UnityEngine.Object.Destroy(z.Root); } catch { } }
        _cards.Clear();
        _worldWidgets.Clear();
        _hotZones.Clear();
        if (_partyToggleRoot != null) { try { UnityEngine.Object.Destroy(_partyToggleRoot); } catch { } _partyToggleRoot = null; }
        _partyToggleBg = null;
        _partyToggleText = null;
        _partyToggleButton = null;
        if (_canvasGo != null)
        {
            try { UnityEngine.Object.Destroy(_canvasGo); } catch { }
            _canvasGo = null;
        }
        _canvas = null;
        _topLeftLayer = null;
        _hotZoneLayer = null;
        _worldLayer = null;
        _topCenterLayer = null;
        _statusBarRoot = null;
        _statusText = null;
        _toastText = null;
        _statusNoticeText = null;
        if (_font != null)
        {
            string fontName = string.Empty;
            try { fontName = _font.name ?? string.Empty; } catch { }
            if (fontName == "CoopHudHD_LatinCJK")
            {
                try { UnityEngine.Object.Destroy(_font); } catch { }
            }
            _font = null;
        }
        _built = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DestroyUiObjects();
    }
}
