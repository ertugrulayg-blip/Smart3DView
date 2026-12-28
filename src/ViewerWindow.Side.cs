using System;
using System.Collections.Generic;
using System.Windows.Controls;
using System.Windows.Media;

namespace Smart3DView;

/// <summary>Alt çubukta Etiket ve "Revit'te göster"; model aç/kapa listesi sol üstte OpenGL üstüne çizilir (GlView).
/// Sağ panel (kategori filtresi + parametreler) 2026-10-07'de kaldırıldı — kullanıcı: "parametre işini boşver, panel
/// hiç olmasın; sol üstte ana dosya ve link adları olsun, komple aç kapa".</summary>
sealed partial class ViewerWindow
{
    readonly HashSet<string> _hidden = new(StringComparer.CurrentCultureIgnoreCase);   // gizli modeller (dosya adı)
    Border? _btnTag, _btnShow;
    bool _tagOn;

    void BuildSide()
    {
        _btnTag = MakeTool("🏷  " + L.T("Etiket", "Tag"),
            L.T("İmlecin altındaki elemanın kategori ve tipini anlık göster  (T)", "Show category and type of the element under the cursor  (T)"), ToggleTag);
        _btnShow = MakeTool("🎯  " + L.T("Revit'te göster", "Show in Revit"),
            L.T("Seçili elemanı Revit'te seç ve göster (ana modeldeki elemanlar)", "Select and show the selected element in Revit (host model elements)"), ShowInRevit);
        _tools.Children.Insert(Math.Min(2, _tools.Children.Count), _btnShow);
        _tools.Children.Insert(Math.Min(2, _tools.Children.Count), _btnTag);
        _view.TagMode = _tagOn;
        _view.ModelToggled += name =>
        {
            if (!_hidden.Remove(name)) _hidden.Add(name);
            _view.SetHiddenModels(_hidden);
            if (_clashOn) _ = RunClash();   // gizlenen modeller çakışmaya girmez
        };
        _view.HiddenChanged += () =>
        {
            int n = _view.HiddenElementCount;
            Flash(n == 0 ? L.T("Gizlenen elemanlar gösterildi.", "Hidden elements are shown again.")
                         : L.T($"{n} eleman gizli — Ctrl+Z geri al, Shift+H tümünü göster.", $"{n} element(s) hidden — Ctrl+Z undo, Shift+H show all."));
            if (_clashOn) _ = RunClash();   // gizlenen elemanlar çakışmaya girmez
        };
        _view.ContextRequested += ShowElementMenu;
    }

    /// <summary>Sağ tık menüsü (kullanıcı isteği 2026-10-09: "objeyi sağ tık hide seçeneği olsun"). p = GL istemci pikseli.</summary>
    void ShowElementMenu(uint id, System.Windows.Point p)
    {
        var menu = new ContextMenu();
        var hide = new MenuItem { Header = L.T("Gizle", "Hide"), InputGestureText = "H", IsEnabled = id != 0 };
        hide.Click += (_, _) => _view.HideElement(id);
        string cat = _view.CategoryName(id);
        int similar = _view.CountSimilar(id);
        var hideSim = new MenuItem
        {
            Header = cat.Length > 0 ? L.T($"Benzerlerini gizle — {cat} ({similar})", $"Hide similar — {cat} ({similar})") : L.T("Benzerlerini gizle", "Hide similar"),
            InputGestureText = "Ctrl+H", IsEnabled = similar > 0,
            ToolTip = L.T("Aynı kategorideki tüm elemanları gizler (bütün modellerde)", "Hides every element of the same category (in all models)")
        };
        hideSim.Click += (_, _) => _view.HideSimilar(id);
        // Sisteme göre gizle (kullanıcı isteği 2026-12-28). Sistem bilgisi ilk kullanımda okunur → ad o zamana dek yazmaz.
        string? sys = _view.SystemName(id);
        bool canSys = sys == null ? _view.IsMepRun(id) && _host != null : sys.Length > 0;
        string sysSuffix = string.IsNullOrEmpty(sys) ? "" : " — " + sys.Replace("_", "__");
        var hideSys = new MenuItem
        {
            Header = L.T("Bu sistemi gizle", "Hide this system") + sysSuffix, IsEnabled = canSys,
            ToolTip = L.T("Aynı sistem tipindeki bütün boru, kanal, fitting ve aksesuarları gizler; sol üstteki listeden geri açılır",
                          "Hides all pipes, ducts, fittings and accessories of the same system type; turn it back on from the list at the top left")
        };
        hideSys.Click += (_, _) => EnsureSystems(() => _view.HideSystem(id));
        var isoSys = new MenuItem
        {
            Header = L.T("Yalnız bu sistemi göster", "Show only this system") + sysSuffix, IsEnabled = canSys,
            ToolTip = L.T("Diğer bütün sistemler gizlenir; mimari, taşıyıcı ve cihazlar kalır", "Hides all other systems; architecture, structure and equipment stay")
        };
        isoSys.Click += (_, _) => EnsureSystems(() => _view.IsolateSystem(id));
        int n = _view.HiddenElementCount;
        var show = new MenuItem { Header = L.T($"Tümünü göster ({n})", $"Show all ({n})"), InputGestureText = "Shift+H", IsEnabled = n > 0 };
        show.Click += (_, _) => _view.ShowAllElements();
        var undo = new MenuItem { Header = L.T("Gizlemeyi geri al", "Undo hide"), InputGestureText = "Ctrl+Z", IsEnabled = _view.CanUndoHide };
        undo.Click += (_, _) => _view.UndoHide();
        menu.Items.Add(hide);
        menu.Items.Add(hideSim);
        menu.Items.Add(hideSys);
        menu.Items.Add(isoSys);
        menu.Items.Add(show);
        menu.Items.Add(undo);
        var dpi = VisualTreeHelper.GetDpi(_view);
        menu.PlacementTarget = _view;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Relative;
        menu.HorizontalOffset = p.X / dpi.DpiScaleX;
        menu.VerticalOffset = p.Y / dpi.DpiScaleY;
        menu.Closed += (_, _) => _view.FocusGl();
        menu.IsOpen = true;
    }

    void ToggleTag()
    {
        _tagOn = !_tagOn;
        _view.TagMode = _tagOn;
        RefreshTools();
        Flash(_tagOn ? L.T("Etiket açık: imleci bir elemanın üstünde gezdir.", "Tag on: hover over an element.") : null);
        _view.FocusGl();
    }

    void ShowInRevit()
    {
        uint id = _view.Selected;
        var scene = _scene;
        if (id == 0 || scene?.Context == null || _host == null) { Flash(L.T("Önce bir elemana tıkla.", "Click an element first.")); return; }
        _host.ShowInRevit(scene.Context, scene, id, msg => Dispatcher.BeginInvoke(() => Flash(msg ?? L.T("Revit'te seçildi.", "Selected in Revit."))));
        _view.FocusGl();
    }

    void RefreshSide()
    {
        if (_btnTag == null || _btnShow == null) return;
        bool dark = Luma(_pal.BgBottom) < 0.45;
        var ink = dark ? Colors.White : Color.FromRgb(0x20, 0x20, 0x20);
        foreach (var (b, on) in new[] { (_btnTag, _tagOn), (_btnShow, false) })
        {
            ((TextBlock)b.Child).Foreground = new SolidColorBrush(on ? Colors.White : ink);
            b.Background = on ? new SolidColorBrush(Color.FromRgb(0x2B, 0x6C, 0xD8)) : new SolidColorBrush(Color.FromArgb(dark ? (byte)0x22 : (byte)0x10, ink.R, ink.G, ink.B));
            b.BorderBrush = new SolidColorBrush(on ? Color.FromRgb(0x2B, 0x6C, 0xD8) : Color.FromArgb(0x40, ink.R, ink.G, ink.B));
        }
        _btnShow.Opacity = _view.Selected > 0 ? 1 : 0.45;   // seçim yoksa soluk
    }
}
