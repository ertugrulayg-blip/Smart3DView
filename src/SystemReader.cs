using System;
using System.Collections.Generic;
using System.Diagnostics;
using Autodesk.Revit.DB;

namespace Smart3DView;

/// <summary>Sahnedeki elemanların tesisat sistemini ve rengini Revit'ten okur (geometriye dokunmaz, dilim dilim).
/// Renk sırası (kullanıcı isteği 2026-12-28): 1) pencerenin açıldığı görünümdeki filtrenin rengi, 2) sistem tipine
/// atanmış renk (grafik geçersiz kılma, yoksa malzemesi), 3) hiçbiri yoksa pencere her sistem tipine ayrı renk verir.</summary>
sealed class SystemReader
{
    sealed class ViewFilter
    {
        public string Name = "";
        public HashSet<long>? Cats;          // null: seçim filtresi
        public ElementFilter? Rule;          // null: kategorideki her eleman
        public ICollection<ElementId>? Ids;  // seçim filtresi (yalnız ana model)
        public int Rgb;
    }

    readonly SceneData _s;
    readonly bool _all;
    readonly List<ViewFilter> _filters = new();
    readonly Dictionary<string, int> _index = new();                          // ad → SysNames sırası + 1
    readonly Dictionary<(int doc, long type), (int sys, int rgb)> _types = new();
    int _i;

    public int Total => _s.ElemSys.Count;
    public int Done => _i;

    public SystemReader(View? view, SceneData scene)
    {
        _s = scene;
        _all = scene.SystemsStale;
        for (int k = 0; k < scene.SysNames.Count; k++) _index[scene.SysNames[k]] = k + 1;
        if (_all) for (int k = 0; k < scene.SysRgb.Count; k++) scene.SysRgb[k] = -1;
        if (view != null) ReadFilters(view);
    }

    void ReadFilters(View view)
    {
        IList<ElementId> ids;
        try { ids = view.GetOrderedFilters(); } catch { return; }   // görünüm türü filtre desteklemiyor
        foreach (var id in ids)
        {
            try
            {
                if (!view.GetIsFilterEnabled(id)) continue;
                int rgb = ColorOf(view.GetFilterOverrides(id));
                if (rgb < 0) continue;   // rengi olmayan filtre: sıradaki filtreye / sistemin rengine bak
                switch (view.Document.GetElement(id))
                {
                    case ParameterFilterElement pf:
                        var cats = new HashSet<long>();
                        foreach (var c in pf.GetCategories()) cats.Add(c.Value);
                        _filters.Add(new ViewFilter { Name = pf.Name, Cats = cats, Rule = pf.GetElementFilter(), Rgb = rgb });
                        break;
                    case SelectionFilterElement sf:
                        _filters.Add(new ViewFilter { Name = sf.Name, Ids = new HashSet<ElementId>(sf.GetElementIds()), Rgb = rgb });
                        break;
                }
            }
            catch { }
        }
    }

    static int Rgb(Color? c) => c != null && c.IsValid ? (c.Red << 16) | (c.Green << 8) | c.Blue : -1;

    /// <summary>Yüzey dolgusu görünümde en belirgin olandır; yoksa çizgi, sonra kesit rengi.</summary>
    static int ColorOf(OverrideGraphicSettings o)
    {
        foreach (var c in new[] { o.SurfaceForegroundPatternColor, o.SurfaceBackgroundPatternColor, o.ProjectionLineColor,
                                  o.CutForegroundPatternColor, o.CutBackgroundPatternColor, o.CutLineColor })
            if (Rgb(c) is var r && r >= 0) return r;
        return -1;
    }

    ViewFilter? Match(Element e, bool host)
    {
        if (_filters.Count == 0 || e.Category is not { } cat) return null;
        foreach (var f in _filters)
        {
            try
            {
                if (f.Ids != null) { if (host && f.Ids.Contains(e.Id)) return f; continue; }
                if (f.Cats!.Contains(cat.Id.Value) && (f.Rule == null || f.Rule.PassesFilter(e))) return f;
            }
            catch { /* kural bu (bağlı) belgede değerlendirilemiyor */ }
        }
        return null;
    }

    int Index(string name)
    {
        if (_index.TryGetValue(name, out int k)) return k;
        _s.SysNames.Add(name); _s.SysRgb.Add(-1);
        return _index[name] = _s.SysNames.Count;
    }

    (int sys, int rgb) TypeInfo(int doc, Document d, ElementId typeId)
    {
        if (_types.TryGetValue((doc, typeId.Value), out var hit)) return hit;
        var res = (0, -1);
        if (d.GetElement(typeId) is MEPSystemType st)
        {
            int rgb = -1;
            try { rgb = Rgb(st.LineColor); } catch { }
            if (rgb < 0) try { rgb = Rgb((d.GetElement(st.MaterialId) as Material)?.Color); } catch { }
            int k = Index(st.Name);
            if (rgb >= 0 && _s.SysRgb[k - 1] < 0) _s.SysRgb[k - 1] = rgb;   // aynı adlı sistemin rengi bir modelde yoksa ötekinden
            res = (k, rgb);
        }
        return _types[(doc, typeId.Value)] = res;
    }

    (int sys, int rgb) SystemOf(int doc, Document d, Element e, BuiltInCategory bic)
    {
        bool pipe = DocPass.PipeCats.Contains(bic), duct = DocPass.DuctCats.Contains(bic);
        if (pipe || duct)
        {
            if (e is FabricationPart fp)
            {
                string svc = "";
                try { svc = fp.ServiceName ?? ""; } catch { }
                if (svc.Length > 0) return (Index(svc), -1);
            }
            var typeId = ElementId.InvalidElementId;
            try
            {
                typeId = e.get_Parameter(pipe ? BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM : BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM)?.AsElementId()
                    ?? ElementId.InvalidElementId;
            }
            catch { }
            if (typeId == ElementId.InvalidElementId) typeId = DocPass.SystemTypeFromConnectors(e);
            if (typeId != ElementId.InvalidElementId && TypeInfo(doc, d, typeId) is { sys: > 0 } t) return t;
            return (Index(pipe ? L.T("Sistemsiz boru", "Piping without system") : L.T("Sistemsiz kanal", "Ducts without system")), 0xA8A8A8);
        }
        if (DocPass.ContainmentCats.Contains(bic))
        {
            // Tava/conduit'in sistemi yok: "Service Type", boşsa kendi tipi.
            string svc = "";
            try { svc = e.get_Parameter(BuiltInParameter.RBS_CTC_SERVICE_TYPE)?.AsString() ?? ""; } catch { }
            if (svc.Length == 0) svc = d.GetElement(e.GetTypeId())?.Name ?? "";
            if (svc.Length > 0) return (Index(svc), -1);
        }
        return (0, -1);
    }

    /// <summary>En fazla <paramref name="seconds"/> çalışır; bittiyse true.</summary>
    public bool Step(double seconds)
    {
        long t0 = Stopwatch.GetTimestamp();
        for (; _i < _s.ElemSys.Count; _i++)
        {
            if (!_all && _s.ElemSys[_i] >= 0) continue;
            if (SceneCollector.Ctx.Since(t0) > seconds) return false;
            int di = _s.ElemDoc[_i];
            var (sys, rgb) = (0, -1);
            try
            {
                if (_s.Docs[di] is Document { IsValidObject: true } d && d.GetElement(new ElementId(_s.ElemRevitId[_i])) is { Category: not null } e)
                {
                    bool host = _s.DocKeys[di] == -1;
                    // İzolasyon/kaplama, taşıdığı boru/kanalın sisteminde sayılır (birlikte gizlensin, aynı renkte olsun).
                    var src = e is InsulationLiningBase ins && d.GetElement(ins.HostElementId) is { Category: not null } h ? h : e;
                    (sys, rgb) = SystemOf(di, d, src, src.Category.BuiltInCategory);
                    var f = Match(src, host);   // izolasyonun kendi filtresine bakılmaz: hep borusuyla aynı renk
                    if (f != null)
                    {
                        rgb = f.Rgb;
                        if (sys == 0) sys = Index("▽ " + f.Name);   // sistemi olmayan (cihaz, pano…) ama filtreye giren eleman
                    }
                    if (src.Category.BuiltInCategory == BuiltInCategory.OST_PipeAccessory) rgb = SceneData.PipeAccessoryRgb;
                    else if (src.Category.BuiltInCategory == BuiltInCategory.OST_MechanicalEquipment) rgb = SceneData.MechEquipmentRgb;
                }
            }
            catch { }
            _s.ElemSys[_i] = sys;
            _s.ElemSysRgb[_i] = rgb;
        }
        _s.SystemsStale = false;
        return true;
    }
}
