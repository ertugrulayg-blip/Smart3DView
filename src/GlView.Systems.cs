using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Smart3DView;

/// <summary>Tesisat sistemleri (kullanıcı isteği 2026-12-28): "Sistem" tonu ve sistem tipine göre gizleme. Liste sol üstte
/// model adlarının altında; satıra tık = gizle/göster, Shift + tık = yalnız bu sistem.</summary>
sealed unsafe partial class GlView
{
    const string TokAll = "\u0001all", TokPage = "\u0001page", TokSys = "\u0001s:";   // model listesindeki özel satırlar
    const string Insul = "\u0001ins";   // _hiddenSystems içinde "izolasyonlar gizli" (geri alma ve tümünü göster kendiliğinden kapsar)
    int _insulCount;
    bool InsulHidden => _hiddenSystems.Contains(Insul);
    int HiddenSystemCount => _hiddenSystems.Count - (InsulHidden ? 1 : 0);

    readonly HashSet<string> _hiddenSystems = new();   // sistem adı → yeni sahnede de geçerli
    bool[] _sysHid = Array.Empty<bool>();              // sıra = ElemSys değeri
    byte[] _sysPx = Array.Empty<byte>();
    List<(string name, int count, Color color)> _sysRows = new();
    uint _sysTex;
    int _sysPage;
    bool _sysDirty = true;   // _sysPx değişti, dokuya yüklenmeli

    public bool HasHiddenSystems => HiddenSystemCount > 0;

    /// <summary>Hiçbir filtrede ve sistem tipinde renk yoksa: sıraya göre birbirinden uzak renkler (altın oranla dönen ton).</summary>
    static int AutoRgb(int i)
    {
        // Kırmızı (mekanik cihaz) ve mavi (boru aksesuarı) çevresi atlanır: tonlar 0,05–0,55 ve 0,67–0,95 arasında.
        double t = (0.2 + i * 0.61803398875) % 1.0 * 0.78, h = (t < 0.5 ? 0.05 + t : 0.17 + t) * 6, s = i % 2 == 0 ? 0.72 : 0.55, l = (i % 3) switch { 0 => 0.50, 1 => 0.62, _ => 0.40 };
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h % 2 - 1)), m = l - c / 2;
        var (r, g, b) = (int)h switch { 0 => (c, x, 0.0), 1 => (x, c, 0.0), 2 => (0.0, c, x), 3 => (0.0, x, c), 4 => (x, 0.0, c), _ => (c, 0.0, x) };
        int B(double v) => (int)Math.Round((v + m) * 255);
        return (B(r) << 16) | (B(g) << 8) | B(b);
    }

    static int SysRgbOf(SceneData s, int i)
    {
        int k = s.ElemSys[i];
        if (s.ElemSysRgb[i] >= 0) return s.ElemSysRgb[i];
        if (k <= 0) return -1;
        return s.SysRgb[k - 1] >= 0 ? s.SysRgb[k - 1] : AutoRgb(k - 1);
    }

    /// <summary>Eleman renk dokusunu, listeyi ve gizli sistem maskesini sahneden yeniden kurar.</summary>
    void BuildSystems()
    {
        var s = _scene!;
        _sysPx = new byte[StateTexWidth * _stateH * 4];
        var count = new int[s.SysNames.Count + 1];
        var votes = new Dictionary<(int, int), int>();   // satırın rengi: sistemin en çok elemanında görünen renk
        for (int i = 0; i < s.ElemSys.Count; i++)
        {
            int k = s.ElemSys[i], rgb = SysRgbOf(s, i);
            if (rgb >= 0)
            {
                int o = 4 * (i + 1);   // BGRA
                _sysPx[o] = (byte)rgb; _sysPx[o + 1] = (byte)(rgb >> 8); _sysPx[o + 2] = (byte)(rgb >> 16); _sysPx[o + 3] = 255;
            }
            if (k <= 0) continue;
            count[k]++;
            votes[(k, rgb)] = votes.GetValueOrDefault((k, rgb)) + 1;
        }
        var best = new Dictionary<int, (int rgb, int n)>();
        foreach (var ((k, rgb), n0) in votes)
        {
            int n = rgb is SceneData.PipeAccessoryRgb or SceneData.MechEquipmentRgb ? 0 : n0;   // sabit renkler satırın rengini belirlemez
            if (!best.TryGetValue(k, out var b) || n > b.n) best[k] = (rgb, n);
        }
        _insulCount = s.ElemInsul.Count(x => x);
        _sysRows = Enumerable.Range(1, s.SysNames.Count).Where(k => count[k] > 0)
            .Select(k => (s.SysNames[k - 1], count[k], Color.FromRgb((byte)(best[k].rgb >> 16), (byte)(best[k].rgb >> 8), (byte)best[k].rgb)))
            .OrderBy(r => r.Item1, StringComparer.CurrentCultureIgnoreCase).ToList();
        _sysDirty = true;
        BuildSysMask();
    }

    void BuildSysMask()
    {
        var names = _scene?.SysNames;
        _sysHid = new bool[(names?.Count ?? 0) + 1];
        if (names != null) for (int k = 0; k < names.Count; k++) _sysHid[k + 1] = _hiddenSystems.Contains(names[k]);
    }

    bool SystemHidden(uint id)
    {
        if (_hiddenSystems.Count == 0 || _scene == null || id == 0 || id > _scene.ElemSys.Count) return false;
        if (_scene.ElemInsul[(int)id - 1] && InsulHidden) return true;
        int k = _scene.ElemSys[(int)id - 1];
        return k > 0 && k < _sysHid.Length && _sysHid[k];
    }

    /// <summary>Sistem bilgisi Revit'ten okundu (sahneye yazıldı): renkler, liste ve gizlenenler yenilenir.</summary>
    public void SystemsChanged()
    {
        if (_scene == null) return;
        BuildSystems();
        ApplyHiddenBits();
        if (Selected > 0 && IsHidden(Selected)) Select(0);
        UploadState();
        Invalidate();
    }

    void UploadSystems()
    {
        if (_sysPx.Length == 0) return;
        if (_sysTex == 0) { uint t; GL.GenTextures(1, &t); _sysTex = t; }
        GL.BindTexture(GL.TEXTURE_2D, _sysTex);
        GL.TexParameteri(GL.TEXTURE_2D, GL.TEXTURE_MIN_FILTER, (int)GL.NEAREST);
        GL.TexParameteri(GL.TEXTURE_2D, GL.TEXTURE_MAG_FILTER, (int)GL.NEAREST);
        fixed (byte* p = _sysPx) GL.TexImage2D(GL.TEXTURE_2D, 0, (int)GL.RGBA8, StateTexWidth, _stateH, 0, GL.BGRA, GL.UNSIGNED_BYTE, p);
        GL.BindTexture(GL.TEXTURE_2D, 0);
    }

    /// <summary>Elemanın sistemi: null henüz okunmadı, "" sistemi yok.</summary>
    public string? SystemName(uint id)
    {
        if (_scene == null || id == 0 || id > _scene.ElemSys.Count) return "";
        int k = _scene.ElemSys[(int)id - 1];
        return k < 0 ? null : k == 0 ? "" : _scene.SysNames[k - 1];
    }

    /// <summary>Boru, kanal, tava/conduit ya da parçası (sistem bilgisi okunmadan önce menüde seçenek çıksın mı).</summary>
    public bool IsMepRun(uint id)
    {
        if (_scene == null || id == 0 || id > _scene.ElemGroup.Count) return false;
        int g = _scene.ElemGroup[(int)id - 1];
        return g >= ClashGroup.PipeCooling && g <= ClashGroup.Containment;
    }

    public void HideSystem(uint id)
    {
        if (SystemName(id) is not { Length: > 0 } n || _hiddenSystems.Contains(n)) return;
        PushUndo();
        _hiddenSystems.Add(n);
        RefreshHidden();
    }

    /// <summary>Diğer bütün sistemler gizlenir; mimari, cihaz vb. sistemsiz elemanlara dokunulmaz.</summary>
    public void IsolateSystem(uint id) { if (SystemName(id) is { Length: > 0 } n) Isolate(n); }

    void Isolate(string name)
    {
        PushUndo();
        _hiddenSystems.RemoveWhere(n => n != Insul);
        foreach (var r in _sysRows) if (r.name != name) _hiddenSystems.Add(r.name);
        RefreshHidden();
    }

    void SystemRowClick(string token, bool shift)
    {
        if (token == TokPage) { _sysPage++; Invalidate(); return; }
        if (token == TokAll)
        {
            PushUndo();
            if (HiddenSystemCount > 0) _hiddenSystems.RemoveWhere(n => n != Insul);
            else foreach (var r in _sysRows) _hiddenSystems.Add(r.name);
            RefreshHidden();
            return;
        }
        string name = token.Substring(TokSys.Length);
        if (shift && name != Insul) { Isolate(name); return; }
        PushUndo();
        if (!_hiddenSystems.Remove(name)) _hiddenSystems.Add(name);
        RefreshHidden();
    }

    /// <summary>Sistem tonunda bütün sistemler; başka tonlarda yalnız gizli olanlar (geri açılabilsin). Pencereye sığmazsa sayfalanır.</summary>
    void DrawSystemList(double x, double y)
    {
        bool full = _pal.Systems;
        var rows = full ? _sysRows : _sysRows.Where(r => _hiddenSystems.Contains(r.name)).ToList();
        bool insul = _insulCount > 0 && (full || InsulHidden);
        if (rows.Count == 0 && !insul) return;
        double Row(string token, string t, Color? sw)
        {
            var style = _modelHover == token ? LabelStyle.Measure : LabelStyle.Tag;
            var (_, w, h) = LabelTexture(t, style, sw);
            DrawTextAt(new Point(x, y), t, style, center: false, sw);
            _modelRects.Add((new Rect(x, y, w, h), token));
            y += h + 3 * Dpi;
            return h + 3 * Dpi;
        }
        y += 6 * Dpi;
        if (insul) Row(TokSys + Insul, (InsulHidden ? "☐  " : "☑  ") + L.T("İzolasyonlar", "Insulation") + $"  ({_insulCount:N0})", null);
        if (rows.Count == 0) return;
        double rh = Row(TokAll, HiddenSystemCount > 0
            ? L.T($"☐  Sistemler — tümünü göster ({rows.Count})", $"☐  Systems — show all ({rows.Count})")
            : L.T($"☑  Sistemler — tümünü gizle ({rows.Count})", $"☑  Systems — hide all ({rows.Count})"), null);
        int fit = Math.Clamp((int)((_h - y - 8 * Dpi) / rh), 2, 100);   // 100: yazı dokusu önbelleği (160) taşmasın
        int per = rows.Count <= fit ? rows.Count : fit - 1;
        int pages = (rows.Count + per - 1) / per, page = _sysPage % pages;
        foreach (var (name, count, color) in rows.Skip(page * per).Take(per))
            Row(TokSys + name, (_hiddenSystems.Contains(name) ? "☐  " : "☑  ") + name + $"  ({count:N0})", color);
        if (pages > 1) Row(TokPage, L.T($"▾  devamı ({page + 1}/{pages})", $"▾  more ({page + 1}/{pages})"), null);
    }
}
