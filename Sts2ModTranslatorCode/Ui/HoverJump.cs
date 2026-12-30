using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using Sts2ModTranslator.Core;

namespace Sts2ModTranslator.Ui;

/// <summary>
/// 단축키(F8) 하나로 <b>마우스가 올라간 카드·유물·포션의 번역 항목</b>을 편집기에서 바로 연다.
/// "플레이하다 어색한 줄을 봤는데 어느 모드의 어느 키인지 찾아야 한다" 를 없애는 진입점.
/// <para>
/// 흐름: 호버 대상 → 모델 ID(<c>Id.Entry</c>) → 로크 테이블(cards/relics/potions) →
/// 그 키를 원문에 가진 지원 모드 → 런 중이면 일시정지 메뉴를 열고 그 위 패널에서 해당 키로 점프.
/// 패널을 별도 레이어에 띄우지 않는 이유는 <see cref="TranslatorPanel.AttachToPause"/> 주석(유령 패널).
/// </para>
/// 대상 해석은 패치 없이 한다 — 호버 중인 Control 에서 부모로 올라가며 NCard/NCardHolder/NRelic/
/// NPotionHolder 등을 찾고, 못 찾으면 지금 떠 있는 호버팁의 owner 들(<c>NHoverTipSet._activeHoverTips</c>)을 본다.
/// </summary>
public partial class HoverJumpNode : Node
{
    public const Key HotKey = Key.F8;
    private const string NodeName = "Sts2ModTranslatorHoverJump";

    /// <summary>패널이 붙을 때까지 기다리는 프레임 한도(일시정지 메뉴는 첫 오픈 때 지연 생성·부착된다).</summary>
    private const int PendingFrameLimit = 90;

    private static TranslatorPanel.JumpTarget? _pending;
    private static int _pendingFrames;

    private CanvasLayer? _toastLayer;
    private Label? _toast;
    private double _toastLeft;

    public static void Install()
    {
        Callable.From(() =>
        {
            try
            {
                if (Engine.GetMainLoop() is not SceneTree tree) return;
                if (tree.Root.HasNode(NodeName)) return;
                tree.Root.AddChild(new HoverJumpNode { Name = NodeName });
            }
            catch (Exception ex)
            {
                MainFile.Logger.Warn($"[Sts2ModTranslator] hover-jump 설치 실패: {ex.Message}");
            }
        }).CallDeferred();
    }

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always; // 일시정지 중에도 대기 요청을 처리
        _toastLayer = new CanvasLayer { Layer = 120 };
        AddChild(_toastLayer);
        _toast = new Label
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _toast.AddThemeFontSizeOverride("font_size", 20);
        _toast.AddThemeColorOverride("font_color", new Color(0.93f, 0.77f, 0.40f));
        _toast.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0));
        _toast.AddThemeConstantOverride("outline_size", 6);
        _toast.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.CenterTop);
        _toast.OffsetTop = 90;
        _toastLayer.AddChild(_toast);
    }

    public override void _Input(InputEvent @event)
    {
        if (@event is not InputEventKey k || !k.Pressed || k.Echo) return;
        if (k.Keycode != HotKey && k.PhysicalKeycode != HotKey) return;
        if (TranslatorPanel.IsOpen) return; // 패널에서 타이핑 중 — 건드리지 않는다

        GetViewport().SetInputAsHandled();
        if (k.ShiftPressed) { ToggleOriginal(); return; }
        try { Trigger(); }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Sts2ModTranslator] hover-jump 실패: {ex.Message}");
            ShowToast("Mod Translator: couldn't open the entry (see log).");
        }
    }

    public override void _Process(double delta)
    {
        if (_pending != null)
        {
            if (TranslatorPanel.TryOpenAt(_pending)) _pending = null;
            else if (++_pendingFrames > PendingFrameLimit)
            {
                _pending = null;
                ShowToast("Mod Translator: the translator panel isn't available on this screen.");
            }
        }

        if (_toast != null && _toast.Visible)
        {
            _toastLeft -= delta;
            if (_toastLeft <= 0) _toast.Visible = false;
        }
    }

    /// <summary>마지막으로 띄운 안내(셀프테스트가 어느 분기를 탔는지 확인하는 용도).</summary>
    internal static string LastToast { get; private set; } = "";

    private void ShowToast(string text)
    {
        LastToast = text;
        if (_toast == null) return;
        _toast.Text = text;
        _toast.Visible = true;
        _toastLeft = 3.0;
    }

    /// <summary>Shift+F8 — 모드를 끄지 않고 게임 화면을 원문 ↔ 번역으로 전환.</summary>
    private void ToggleOriginal()
    {
        try
        {
            TranslationSync.SetShowOriginal(!TranslationSync.ShowOriginal);
            ShowToast(TranslationSync.ShowOriginal
                ? "Mod Translator: showing ORIGINAL text (Shift+F8 to go back)."
                : "Mod Translator: showing translations.");
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Sts2ModTranslator] 원문 전환 실패: {ex.Message}");
            ShowToast("Mod Translator: couldn't switch the text (see log).");
        }
    }

    private void Trigger()
    {
        var model = FindHoveredModel(GetViewport());
        if (model == null)
        {
            ShowToast("Mod Translator: hover a card, relic or potion, then press F8.");
            return;
        }

        string table = model switch
        {
            CardModel => "cards",
            RelicModel => "relics",
            PotionModel => "potions",
            _ => "",
        };
        string entry = model.Id.Entry;
        var target = Resolve(table, entry);
        if (target == null)
        {
            ShowToast($"Mod Translator: {entry} isn't from a translatable mod.");
            return;
        }

        Request(target);
    }

    /// <summary>대상 항목 열기를 예약한다. 패널이 붙는 대로 <see cref="_Process"/> 가 연다.</summary>
    internal static void Request(TranslatorPanel.JumpTarget target)
    {
        // 런 중이고 일시정지 메뉴가 닫혀 있으면 연다(패널은 그 메뉴의 자식). 메인 메뉴(도감 등)는 그대로.
        if (NRun.Instance != null && !IsPauseMenuOpen()) OpenPauseMenu();

        _pending = target;
        _pendingFrames = 0;
    }

    /// <summary>테이블·엔트리 → 그 키를 원문에 가진 지원 모드와 점프할 키. 없으면 null(바닐라 등).</summary>
    internal static TranslatorPanel.JumpTarget? Resolve(string table, string entry)
    {
        var scan = TranslationSync.CurrentScan;
        if (scan == null || table.Length == 0) return null;
        string prefix = entry + ".";
        foreach (var mod in scan.Supported)
        {
            if (!mod.EngByTable.TryGetValue(table, out var keys)) continue;
            var mine = keys.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (mine.Count == 0) continue;
            // 설명이 고칠 일이 가장 많은 줄 — 있으면 거기로, 없으면 사전순 첫 키(같은 엔트리 묶음의 맨 위).
            string key = mine.Contains(prefix + "description")
                ? prefix + "description"
                : mine.OrderBy(k => k, StringComparer.Ordinal).First();
            return new TranslatorPanel.JumpTarget(mod, table, key);
        }
        return null;
    }

    // ── 호버 대상 해석 ─────────────────────────────────────────
    private const int MaxAncestors = 8;

    internal static AbstractModel? FindHoveredModel(Viewport vp)
    {
        var hovered = vp.GuiGetHoveredControl();
        var m = ModelFromAncestors(hovered);
        if (m != null) return m;

        // 호버 컨트롤이 히트박스가 아닌 경우(마우스 필터 Ignore 등) — 지금 호버팁을 띄운 owner 들을 본다.
        foreach (var owner in ActiveHoverTipOwners())
        {
            m = ModelFromAncestors(owner);
            if (m != null) return m;
        }
        return null;
    }

    internal static AbstractModel? ModelFromAncestors(Node? node)
    {
        for (int i = 0; node != null && i < MaxAncestors; i++, node = node.GetParent())
        {
            if (!GodotObject.IsInstanceValid(node)) return null;
            var m = ModelOf(node);
            if (m != null) return m;
        }
        return null;
    }

    private static AbstractModel? ModelOf(object o)
    {
        try
        {
            switch (o)
            {
                case NCard c: return c.Model;
                case NCardHolder h: return h.CardModel;
                case NRelic r: return r.Model;
                case NPotion p: return p.Model;
                case NPotionHolder ph: return ph.Potion?.Model;
            }
            // 그 밖의 홀더/상점 슬롯 — 공개 속성 중 카드·유물·포션(모델 또는 노드)을 가리키는 것.
            foreach (var prop in ModelProps(o.GetType()))
            {
                var v = prop.GetValue(o);
                var m = v switch
                {
                    CardModel or RelicModel or PotionModel => (AbstractModel)v,
                    NCard c => c.Model,
                    NRelic r => r.Model,
                    NPotion p => p.Model,
                    _ => null,
                };
                if (m != null) return m;
            }
        }
        catch { /* 아직 모델이 안 붙은 노드 등 — 다음 조상으로 */ }
        return null;
    }

    private static readonly Dictionary<Type, PropertyInfo[]> _propCache = new();
    private static readonly Type[] _modelish =
        { typeof(CardModel), typeof(RelicModel), typeof(PotionModel), typeof(NCard), typeof(NRelic), typeof(NPotion) };

    private static PropertyInfo[] ModelProps(Type t)
    {
        if (_propCache.TryGetValue(t, out var props)) return props;
        props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && _modelish.Any(m => m.IsAssignableFrom(p.PropertyType)))
            .ToArray();
        _propCache[t] = props;
        return props;
    }

    private static readonly FieldInfo? ActiveTipsField =
        AccessTools.Field(typeof(NHoverTipSet), "_activeHoverTips");

    private static IEnumerable<Control> ActiveHoverTipOwners()
    {
        if (ActiveTipsField?.GetValue(null) is not IDictionary dict) yield break;
        foreach (var key in dict.Keys.Cast<object>().ToList())
            if (key is Control c && GodotObject.IsInstanceValid(c)) yield return c;
    }

    // ── 일시정지 메뉴 ──────────────────────────────────────────
    internal static bool IsPauseMenuOpen() =>
        NCapstoneContainer.Instance?.CurrentCapstoneScreen is NCapstoneSubmenuStack s
        && s.ScreenType == MegaCrit.Sts2.Core.Entities.Multiplayer.NetScreenType.PauseMenu;

    /// <summary>
    /// 상단바 일시정지 버튼이 눌린 것과 똑같이 연다. 버튼의 OnRelease 가 메뉴 생성·Initialize(runState)·
    /// 버튼 상태 갱신까지 하므로 직접 흉내 내지 않는다. ★열려 있을 때 부르면 닫히므로 호출 전에 확인할 것.
    /// </summary>
    private static void OpenPauseMenu()
    {
        var btn = NRun.Instance?.GlobalUi?.TopBar?.Pause;
        if (btn == null) return;
        AccessTools.Method(btn.GetType(), "OnRelease")?.Invoke(btn, null);
    }
}
