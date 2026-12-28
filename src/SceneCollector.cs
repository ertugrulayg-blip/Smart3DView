using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using P3 = System.Windows.Media.Media3D.Point3D;
using V3 = System.Windows.Media.Media3D.Vector3D;

namespace Smart3DView;

/// <summary>Kutuyla kesişen elemanların geometrisini KIRPMADAN toplar (kesme işini GPU yapar → pencerede kutu anında
/// küçültülüp taşınabilir). Her elemana sistem rengi, çakışma grubu ve connector bağlantıları eklenir.</summary>
static class SceneCollector
{
    /// <param name="prev">Kutu büyütme: verilirse onun elemanları korunur, Revit'ten yalnız henüz okunmamış elemanlar
    /// istenir (eskiden her büyütmede tüm alan baştan okunuyordu — kullanıcı raporu 2026-10-07 "biraz fazla uzun sürüyor").</param>
    public static SceneData Collect(Document doc, View? activeView, ClipBox box, SceneData? prev = null)
    {
        var job = new SceneJob(doc, activeView, box, prev);
        while (!job.Step(double.PositiveInfinity)) { }
        return job.Result;
    }

    /// <summary>Kutunun (yerel) belge koordinatlarındaki eksen hizalı sınırı.</summary>
    internal static Outline DocOutline(Ctx c, Transform toDoc)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
        foreach (var p0 in BoxResolver.Corners(c.Min, c.Max))
        {
            var p = toDoc.OfPoint(p0);
            x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z);
            x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
        }
        return new Outline(new XYZ(x0, y0, z0), new XYZ(x1, y1, z1));
    }

    internal sealed class Ctx
    {
        public readonly SceneData Scene;
        public readonly XYZ Min, Max;
        public readonly Stopwatch Watch = new();   // yalnız çalışılan dilimler (aradaki Revit boşlukları sayılmaz)
        public double GeometrySeconds, TriSeconds, EdgeSeconds, InfoSeconds;
        public static double Since(long t0) => (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
        public Ctx(SceneData scene, XYZ min, XYZ max) { Scene = scene; Min = min; Max = max; }
    }
}

/// <summary>Dilim dilim okuma (kullanıcı isteği 2026-10-08: büyük alana sürükleyince Revit "yanıt vermiyor"a
/// düşüyordu). Kurulum yalnız eleman listesini çıkarır (hızlı; <see cref="Total"/> onay sorusu için). Her
/// <see cref="Step"/> verilen süre dolana kadar eleman okur ve döner → arada Revit ve pencere mesajlarını işler,
/// ilerleme gösterilir, Esc iptal eder. Ana modelin düz tavaları en sona bırakılır: geçici Fine görünüm bir işlem
/// (transaction) ister ve işlem tek dilim içinde açılıp geri alınmalı.</summary>
sealed class SceneJob : IDisposable
{
    // Bekçi (kullanıcı raporu 2026-10-08: bir elemanda dakikalarca takılıp Revit kapatılınca hangi eleman olduğu
    // bilinmiyordu): okunan eleman bir alanda tutulur; arka plan zamanlayıcısı 10 sn'den uzun sürerse eleman BİTMEDEN
    // günlüğe yazar. Revit API'sine dokunmaz, yalnız metni dosyaya ekler.
    string? _cur;                 // "model · kategori · ID"
    long _curStart;               // Stopwatch zaman damgası
    bool _curLogged;
    System.Threading.Timer? _watch;

    void Watch(object? _)
    {
        var cur = _cur;
        if (cur == null || _curLogged) return;
        double s = SceneCollector.Ctx.Since(Interlocked.Read(ref _curStart));
        if (s < 10) return;
        _curLogged = true;
        AppendLog($"STILL READING after {s:0} s: {cur}");
    }

    static void AppendLog(string line)
    {
        try
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Product.Name);
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "slow-elements.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{line}\r\n");
        }
        catch { }
    }

    /// <summary>Bekçiyi başlatır (dilimli okumalarda).</summary>
    public void StartWatch() => _watch ??= new System.Threading.Timer(Watch, null, 2000, 2000);

    public void Dispose() { _watch?.Dispose(); _watch = null; _cur = null; }

    readonly Document _doc;
    readonly ClipBox _box;
    readonly SceneCollector.Ctx _ctx;
    readonly List<(DocPass pass, List<ElementId> ids)> _work = new();
    readonly List<string> _titles = new();   // _work ile aynı sıra: model adı
    readonly List<ElementId> _trays = new();
    int _pass, _pos, _done, _host = -1;   // _host: ana modelin _work sırası (seçilmediyse -1)
    bool _finished;

    public int Total { get; }
    public int Done => _done;
    public SceneData Result => _ctx.Scene;
    /// <summary>Şimdiye kadar eleman başına geçen süre (kalan süre tahmini için).</summary>
    public double SecondsPerElement => _done == 0 ? 0 : _ctx.Watch.Elapsed.TotalSeconds / _done;

    /// <param name="include">Verilirse yalnız true dönen belgeler okunur (li null = ana model). Web'e aktarımda seçilen modeller.</param>
    /// <param name="hostOnly">Yenile: ana modelden yalnız bu elemanlar okunur (değişenler; sahneden önce çıkarılmış olmalı).</param>
    public SceneJob(Document doc, View? activeView, ClipBox box, SceneData? prev, Func<RevitLinkInstance?, Document, bool>? include = null,
        HashSet<long>? hostOnly = null)
    {
        _doc = doc; _box = box;
        var scene = prev?.CloneForAppend() ?? new SceneData();
        scene.Source = box.Source;
        _ctx = new SceneCollector.Ctx(scene, box.Min, box.Max);
        _ctx.Watch.Start();
        var frameInv = box.Frame.Inverse;
        // 3B görünümde kullanıcının gizlediği elemanlar/kategoriler görünmesin; planda ise tavan vb. kesit üstü
        // elemanlar "görünür" sayılmadığı için tüm belge taranır.
        ElementId? viewId = activeView is View3D v3 && !v3.IsTemplate ? activeView.Id : null;

        // Okunacak belgeler: ana model + bağlı model örnekleri (aynı model iki kez bağlıysa iki geçiş).
        var passes = new List<(long key, Document d, Transform toLocal, RevitLinkInstance? li)> { (-1, doc, frameInv, null) };
        var links = viewId != null ? new FilteredElementCollector(doc, viewId) : new FilteredElementCollector(doc);
        foreach (RevitLinkInstance li in links.OfClass(typeof(RevitLinkInstance)))
            if (li.GetLinkDocument() is { } ld) passes.Add((li.Id.Value, ld, frameInv.Multiply(li.GetTotalTransform()), li));

        foreach (var (key, d, toLocal, li) in passes)
        {
            if (include != null && !include(li, d)) continue;
            int di = -1;
            for (int k = 0; k < scene.Docs.Count && k < scene.DocKeys.Count; k++)
                if (scene.DocKeys[k] == key && (ReferenceEquals(scene.Docs[k], d) || scene.Docs[k] is Document od && od.IsValidObject && od.Equals(d))) { di = k; break; }
            if (di < 0)
            {
                if (scene.Docs.Count > 250) continue;
                di = scene.Docs.Count;
                scene.Docs.Add(d);
                scene.DocKeys.Add(key);
                scene.DocNames.Add(d.Title);
            }
            Dictionary<long, uint>? existing = null;
            if (prev != null)
            {
                existing = new Dictionary<long, uint>();
                for (int j = 0; j < scene.ElemDoc.Count; j++)
                    if (scene.ElemDoc[j] == di) existing[scene.ElemRevitId[j]] = (uint)(j + 1);
            }
            var pass = new DocPass(_ctx, d, toLocal, li == null ? viewId : null, li == null ? null : d.Title, (byte)di, null, existing, li == null ? hostOnly : null);
            var ids = pass.Prepare();
            if (li == null) _host = _work.Count;
            _work.Add((pass, ids));
            _titles.Add(d.Title);
            Total += ids.Count;
        }
        _ctx.Watch.Stop();
    }

    const double SlowSeconds = 5;

    /// <summary>O an okunan model.</summary>
    public string CurrentModel => _pass < _titles.Count ? _titles[_pass] : "";
    /// <summary>Son yavaş eleman (model · kategori · ID · süre); yoksa null.</summary>
    public string? SlowNote { get; private set; }

    /// <summary>Tek elemanı okumak uzun sürdü: notu tut ve %LOCALAPPDATA%\Smart3DView\slow-elements.log'a yaz
    /// (kullanıcı raporu 2026-10-08: tüm model aktarımında bağlı modelde eleman başına ~2 dk).</summary>
    void NoteSlow(string model, Document d, ElementId id, double seconds)
    {
        string cat = "";
        try { cat = d.GetElement(id)?.Category?.Name ?? ""; } catch { }
        SlowNote = $"{model} · {cat} · ID {id.Value} · {seconds:0} s";
        AppendLog(SlowNote);
    }

    /// <summary>En fazla <paramref name="seconds"/> çalışır (eleman sınırında durur); iş bittiyse true.</summary>
    public bool Step(double seconds)
    {
        if (_finished) return true;
        _ctx.Watch.Start();
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            while (_pass < _work.Count)
            {
                var (pass, ids) = _work[_pass];
                bool host = _pass == _host;
                while (_pos < ids.Count)
                {
                    var id = ids[_pos++];
                    _done++;
                    long te = Stopwatch.GetTimestamp();
                    if (_watch != null)
                    {
                        string cat = "";
                        try { cat = pass.Doc.GetElement(id)?.Category?.Name ?? ""; } catch { }
                        Interlocked.Exchange(ref _curStart, te);
                        _curLogged = false;
                        _cur = $"{_titles[_pass]} · {cat} · ID {id.Value}";
                    }
                    if (!pass.Process(id, deferTrays: host)) _trays.Add(id);
                    _cur = null;
                    double el = SceneCollector.Ctx.Since(te);
                    if (el > SlowSeconds) NoteSlow(_titles[_pass], pass.Doc, id, el);
                    if (SceneCollector.Ctx.Since(t0) > seconds) return false;
                }
                if (!host) pass.Finish();
                _pass++; _pos = 0;
            }
            if (_host >= 0) ReadHostTrays(_work[_host].pass);
            Complete();
            _finished = true;
            Dispose();
            return true;
        }
        finally { _ctx.Watch.Stop(); }
    }

    // Düz kablo tavaları (ladder/kafes) Revit'te yalnız FINE detaylı bir görünümden okunursa basamaklı gelir;
    // görünümsüz Options.DetailLevel=Fine onlarda işe yaramıyor (kullanıcı raporu, 2026-10-07: "fittingler fine,
    // tavalar coarse"). Geri alınan bir işlem içinde geçici Fine 3B görünüm açılır, tavalar onunla okunur, sonra
    // RollBack → modelde iz kalmaz. Açılamazsa (salt-okunur belge vb.) normal okunur.
    // Bağlı modellerin tavaları normal okunur: Fine için denenen üç yol da işe yaramadı ya da Revit'i kilitledi
    // (1.12.0, 1.13.1, 1.13.3 — 2026-10-07/08).
    void ReadHostTrays(DocPass host)
    {
        Transaction? tmp = null;
        try
        {
            if (_trays.Count > 0 && !_doc.IsReadOnly && !_doc.IsModifiable && !_doc.IsFamilyDocument)
            {
                ViewFamilyType? vft = null;
                foreach (ViewFamilyType t in new FilteredElementCollector(_doc).OfClass(typeof(ViewFamilyType)))
                    if (t.ViewFamily == ViewFamily.ThreeDimensional) { vft = t; break; }
                if (vft != null)
                {
                    tmp = new Transaction(_doc, Product.Name + " temp view");
                    if (tmp.Start() == TransactionStatus.Started)
                    {
                        var fv = View3D.CreateIsometric(_doc, vft.Id);
                        if (fv.ViewTemplateId != ElementId.InvalidElementId) fv.ViewTemplateId = ElementId.InvalidElementId;
                        fv.DetailLevel = ViewDetailLevel.Fine;
                        _doc.Regenerate();
                        host.TrayOpt = new Options { View = fv, ComputeReferences = false, IncludeNonVisibleObjects = false };
                    }
                }
            }
        }
        catch { host.TrayOpt = null; }
        try
        {
            foreach (var id in _trays) host.Process(id, deferTrays: false);
            host.Finish();
        }
        finally
        {
            host.TrayOpt = null;
            try { if (tmp != null && tmp.HasStarted() && !tmp.HasEnded()) tmp.RollBack(); } catch { }
            tmp?.Dispose();
        }
    }

    void Complete()
    {
        var scene = _ctx.Scene;
        var ctx = _ctx;
        scene.FormatLength = LengthFormat.Make(_doc);
        scene.FrameAngle = Math.Atan2(_box.Frame.BasisX.Y, _box.Frame.BasisX.X);
        scene.BoxMin = new[] { _box.Min.X, _box.Min.Y, _box.Min.Z };
        scene.BoxMax = new[] { _box.Max.X, _box.Max.Y, _box.Max.Z };
        scene.Seconds = ctx.Watch.Elapsed.TotalSeconds;
        scene.CumSeconds += scene.Seconds;
        scene.CumRead += _done;
        scene.GeoSeconds = ctx.GeometrySeconds; scene.TriSeconds = ctx.TriSeconds + ctx.EdgeSeconds; scene.InfoSeconds = ctx.InfoSeconds;
        scene.Timing = L.T(
            $"Revit geometri {ctx.GeometrySeconds:0.00} sn · üçgenleme {ctx.TriSeconds:0.00} sn · kenar {ctx.EdgeSeconds:0.00} sn · sistem bilgisi {ctx.InfoSeconds:0.00} sn · toplam {scene.Seconds:0.00} sn",
            $"Revit geometry {ctx.GeometrySeconds:0.00} s · triangulation {ctx.TriSeconds:0.00} s · edges {ctx.EdgeSeconds:0.00} s · system info {ctx.InfoSeconds:0.00} s · total {scene.Seconds:0.00} s");
    }
}

/// <summary>Tek bir belge (ana model ya da bağlı model) için toplama geçişi.</summary>
sealed class DocPass
{
    const double SmoothEdgeCos = 0.985; // ≈ 10°: teğet yüzler arası kenar (boru dikiş çizgisi vb.) çizilmez

    static readonly HashSet<BuiltInCategory> Excluded = new()
    {
        BuiltInCategory.OST_RvtLinks, BuiltInCategory.OST_Cameras, BuiltInCategory.OST_Rooms,
        BuiltInCategory.OST_MEPSpaces, BuiltInCategory.OST_Areas, BuiltInCategory.OST_HVAC_Zones,
        BuiltInCategory.OST_Mass, BuiltInCategory.OST_PointClouds, BuiltInCategory.OST_SectionBox,
        BuiltInCategory.OST_VolumeOfInterest, BuiltInCategory.OST_Lines, BuiltInCategory.OST_Levels,
        BuiltInCategory.OST_Grids, BuiltInCategory.OST_LightingFixtureSource, BuiltInCategory.OST_RoomSeparationLines,
        BuiltInCategory.OST_MEPSpaceSeparationLines, BuiltInCategory.OST_ShaftOpening,
        BuiltInCategory.OST_IOSModelGroups, BuiltInCategory.OST_Assemblies,
    };

    static readonly HashSet<BuiltInCategory> Horizontal = new()
    {
        BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_Stairs,
        BuiltInCategory.OST_StairsRuns, BuiltInCategory.OST_StairsLandings, BuiltInCategory.OST_StairsRailing,
        BuiltInCategory.OST_Ramps, BuiltInCategory.OST_Topography, BuiltInCategory.OST_Toposolid,
        BuiltInCategory.OST_RoofSoffit, BuiltInCategory.OST_Fascia, BuiltInCategory.OST_Gutter, BuiltInCategory.OST_EdgeSlab,
    };

    static readonly HashSet<BuiltInCategory> Structure = new()
    {
        BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralFoundation,
        BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralTruss, BuiltInCategory.OST_StructConnections,
    };

    internal static readonly HashSet<BuiltInCategory> PipeCats = new()
    {
        BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PipeAccessory,
        BuiltInCategory.OST_FlexPipeCurves, BuiltInCategory.OST_PipeInsulations, BuiltInCategory.OST_Sprinklers,
        BuiltInCategory.OST_FabricationPipework,
    };

    internal static readonly HashSet<BuiltInCategory> DuctCats = new()
    {
        BuiltInCategory.OST_DuctCurves, BuiltInCategory.OST_DuctFitting, BuiltInCategory.OST_DuctAccessory,
        BuiltInCategory.OST_DuctTerminal, BuiltInCategory.OST_FlexDuctCurves, BuiltInCategory.OST_DuctInsulations,
        BuiltInCategory.OST_DuctLinings, BuiltInCategory.OST_FabricationDuctwork,
    };

    internal static readonly HashSet<BuiltInCategory> ContainmentCats = new()
    {
        BuiltInCategory.OST_CableTray, BuiltInCategory.OST_CableTrayFitting, BuiltInCategory.OST_Conduit,
        BuiltInCategory.OST_ConduitFitting, BuiltInCategory.OST_FabricationContainment,
    };

    static readonly HashSet<BuiltInCategory> ElectricalCats = new()
    {
        BuiltInCategory.OST_ElectricalEquipment, BuiltInCategory.OST_ElectricalFixtures, BuiltInCategory.OST_LightingFixtures,
        BuiltInCategory.OST_LightingDevices, BuiltInCategory.OST_FireAlarmDevices, BuiltInCategory.OST_DataDevices,
        BuiltInCategory.OST_CommunicationDevices, BuiltInCategory.OST_SecurityDevices, BuiltInCategory.OST_NurseCallDevices,
        BuiltInCategory.OST_TelephoneDevices,
    };

    static readonly HashSet<BuiltInCategory> MechEquipCats = new()
    {
        BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_PlumbingFixtures,
    };

    // Mimari çakışma grubu (kullanıcı 2026-10-09: "duvar döşemeleri de kat", "merdiven çatıyı da kat", "tavanı da kat").
    // Kendi aralarında denetlenmez (aynı grup); tesisat ve taşıyıcıyla denetlenir.
    static readonly HashSet<BuiltInCategory> ArchCats = new()
    {
        BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ceilings,
        BuiltInCategory.OST_Stairs, BuiltInCategory.OST_StairsRuns, BuiltInCategory.OST_StairsLandings,
    };

    readonly SceneCollector.Ctx _c;
    readonly Document _doc;
    readonly Transform _toLocal, _toDoc;
    readonly ElementId? _viewId;
    readonly string? _linkName;
    readonly byte _docIdx;
    /// <summary>Ana model düz tavaları için geçici Fine görünümlü seçenekler (SceneJob son dilimde verir).</summary>
    public Options? TrayOpt;
    public Document Doc => _doc;
    readonly Dictionary<long, uint>? _existing;            // kutu büyütme: zaten sahnede olanlar (Revit no → sahne no)
    readonly Options _opt = new() { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false, IncludeNonVisibleObjects = false };
    readonly Dictionary<long, bool> _glass = new();
    readonly Dictionary<long, bool> _skipStyle = new();
    readonly Dictionary<long, (SysColor, int)> _sysTypeInfo = new();
    // Bu belgedeki Revit eleman no → sahne no; geçiş sonunda izolasyon-taşıyıcı ve connector ilişkileri buna çevrilir.
    readonly Dictionary<long, uint> _sceneId = new();
    readonly List<(uint id, long host)> _pendingHost = new();
    readonly List<(uint id, long other)> _pendingConn = new();   // sprinkler → bağlı olduğu boru/fitting (Revit no)
    readonly HashSet<long>? _only;                         // Yenile: yalnız bu elemanlar okunur (Revit'te değişenler)
    readonly double _x0, _y0, _z0, _x1, _y1, _z1; // kutu (yerel)
    Tone _tone;
    uint _id;
    bool _emitted;

    public DocPass(SceneCollector.Ctx c, Document doc, Transform docToLocal, ElementId? viewId, string? linkName, byte docIdx, Options? trayOpt,
        Dictionary<long, uint>? existing = null, HashSet<long>? only = null)
    {
        _c = c; _doc = doc; _toLocal = docToLocal; _toDoc = docToLocal.Inverse; _viewId = viewId; _linkName = linkName;
        _docIdx = docIdx; TrayOpt = trayOpt; _existing = existing; _only = only;
        if (existing != null) foreach (var kv in existing) _sceneId[kv.Key] = kv.Value;   // yeni elemanların bağlantıları eskilere de çözülsün
        _x0 = c.Min.X; _y0 = c.Min.Y; _z0 = c.Min.Z; _x1 = c.Max.X; _y1 = c.Max.Y; _z1 = c.Max.Z;
    }

    /// <summary>Kutuya giren, okunacak elemanlar (hızlı ön eleme: kategori, dışlananlar, zaten yüklüler).</summary>
    public List<ElementId> Prepare()
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
        foreach (var c in BoxResolver.Corners(_c.Min, _c.Max))
        {
            var p = _toDoc.OfPoint(c);
            x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z);
            x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
        }
        var outline = new Outline(new XYZ(x0, y0, z0), new XYZ(x1, y1, z1));
        var col = _viewId != null ? new FilteredElementCollector(_doc, _viewId) : new FilteredElementCollector(_doc);
        col.WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(outline));
        ICollection<ElementId> ids = col.ToElementIds();
        // Revit kesit kutusu açık 3B görünüm: görünüm toplayıcısı kesit kutusunun dışındakileri hiç vermez → kutu
        // Revit'in kesit kutusundan büyütülünce bağlı modeller gelir, ana modelinkiler gelmezdi (kullanıcı raporu
        // 2026-10-15). Kutunun dışındakiler görünümsüz toplanır; görünüm gizlemesi (eleman, kategori, filtre,
        // çalışma kümesi) elle uygulanır.
        HashSet<long>? inView = null;
        View3D? sbView = null;
        BoundingBoxXYZ? sb = null;
        if (_viewId != null && _doc.GetElement(_viewId) is View3D v3 && v3.IsSectionBoxActive)
        {
            sbView = v3;
            sb = v3.GetSectionBox();
            inView = new HashSet<long>();
            foreach (var id in ids) inView.Add(id.Value);
            ids = new FilteredElementCollector(_doc).WhereElementIsNotElementType()
                .WherePasses(new BoundingBoxIntersectsFilter(outline)).ToElementIds();
        }
        var res = new List<ElementId>();
        foreach (var id in ids)
        {
            if (_only != null && !_only.Contains(id.Value)) continue;   // Yenile: yalnız değişenler açılır
            if (_existing != null && _existing.ContainsKey(id.Value)) continue;   // zaten yüklü (kutu büyütme)
            if (_doc.GetElement(id) is not { } e) continue;
            if (e is RevitLinkInstance || e is ImportInstance || e.ViewSpecific) continue;
            var cat = e.Category;
            if (cat == null || cat.CategoryType != CategoryType.Model) continue;
            if (Excluded.Contains(cat.BuiltInCategory)) continue;
            if (inView != null && !inView.Contains(id.Value) && !VisibleOutsideSectionBox(e, cat, sbView!, sb!)) continue;
            res.Add(e.Id);
        }
        return res;
    }

    List<(ParameterFilterElement f, ICollection<ElementId> cats)>? _hiddenFilters;

    /// <summary>Kesit kutulu görünümün toplayıcısının vermediği eleman: kesit kutusunun içinde kalıyorsa gerçekten
    /// gizlidir; dışındaysa görünüm gizlemesi (eleman, kategori, gizleyen filtre, çalışma kümesi) yoksa okunur.</summary>
    bool VisibleOutsideSectionBox(Element e, Category cat, View3D v, BoundingBoxXYZ sb)
    {
        try
        {
            if (e.get_BoundingBox(null) is not { } bb) return false;
            var inv = sb.Transform.Inverse;
            bool inside = true;
            const double tol = 1e-3;
            foreach (var c in BoxResolver.Corners(bb.Min, bb.Max))
            {
                var p = inv.OfPoint(c);
                if (p.X < sb.Min.X - tol || p.Y < sb.Min.Y - tol || p.Z < sb.Min.Z - tol
                    || p.X > sb.Max.X + tol || p.Y > sb.Max.Y + tol || p.Z > sb.Max.Z + tol) { inside = false; break; }
            }
            if (inside) return false;   // kesit kutusunun içinde ama görünümde yok → gizlenmiş

            if (e.IsHidden(v)) return false;
            if (v.GetCategoryHidden(cat.Id) || cat.Parent != null && v.GetCategoryHidden(cat.Parent.Id)) return false;
            if (_doc.IsWorkshared && e.WorksetId != WorksetId.InvalidWorksetId && !v.IsWorksetVisible(e.WorksetId)) return false;
            if (_hiddenFilters == null)
            {
                _hiddenFilters = new();
                foreach (var fid in v.GetFilters())
                    if (!v.GetFilterVisibility(fid) && _doc.GetElement(fid) is ParameterFilterElement pf)
                        _hiddenFilters.Add((pf, pf.GetCategories()));
            }
            foreach (var (pf, cats) in _hiddenFilters)
                if (cats.Contains(cat.Id) && pf.GetElementFilter() is { } ef && ef.PassesFilter(e)) return false;
            return true;
        }
        catch { return true; }
    }

    /// <summary>Tek elemanı okur. deferTrays ise düz tava okunmaz, false döner (Fine görünümle en sona kalır).</summary>
    public bool Process(ElementId eid, bool deferTrays)
    {
        var scene = _c.Scene;
        if (_doc.GetElement(eid) is not { } e || e.Category is not { } cat) return true;   // arada silinmiş
        var bic = cat.BuiltInCategory;
        if (deferTrays && bic == BuiltInCategory.OST_CableTray) return false;
        GeometryElement? ge;
        long tg = Stopwatch.GetTimestamp();
        try { ge = e.get_Geometry(TrayOpt != null && bic == BuiltInCategory.OST_CableTray ? TrayOpt : _opt); } catch { return true; }
        finally { _c.GeometrySeconds += SceneCollector.Ctx.Since(tg); }
        if (ge == null) return true;
        _tone = Horizontal.Contains(bic) ? Tone.Horizontal
            : Structure.Contains(bic) ? Tone.Structure
            : PipeCats.Contains(bic) || DuctCats.Contains(bic) || ContainmentCats.Contains(bic)
              || ElectricalCats.Contains(bic) || MechEquipCats.Contains(bic) ? Tone.Mep
            : Tone.General;
        _emitted = false;
        _id = (uint)scene.Labels.Count + 1;
        Walk(ge, 0);
        if (!_emitted) return true;

        long ti = Stopwatch.GetTimestamp();
        scene.Labels.Add(Label(e, cat));
        scene.ElemCat.Add((ushort)scene.CatIndex(cat.Name, Discipline(bic)));
        scene.ElemRevitId.Add(e.Id.Value);
        scene.ElemUid.Add(e.UniqueId);
        scene.ElemVer.Add(VersionOf(e));
        scene.ElemSys.Add(-1);
        scene.ElemSysRgb.Add(-1);
        scene.ElemInsul.Add(e is InsulationLiningBase);
        scene.ElemDoc.Add(_docIdx);
        var (color, group, host) = QuickClassify(e, bic);
        scene.ElemTag.Add("");
        scene.ElemColor.Add((byte)color);
        scene.ElemDetail.Add(DetailOf(bic, color, group));
        scene.ElemGroup.Add(group);
        scene.ElemCanon.Add(_id);
        _sceneId[e.Id.Value] = _id;
        if (host != null) _pendingHost.Add((_id, host.Value));
        // Sprinkler başlığı ucundaki boru/fittinge oturur → "dokunma" toleransında çakışma sayılıyordu. Yalnız
        // sprinklerin connector'ları okunur (az sayıda; 1.13.0'da tüm elemanlarınki hız için kaldırılmıştı).
        // Mekanik ekipman/vitrifiye de (santral–kanal, kazan–boru): yardımda "connector ile bağlılar çakışmaz" yazıyor.
        if (bic == BuiltInCategory.OST_Sprinklers || MechEquipCats.Contains(bic)) ReadConnections(e);
        _c.InfoSeconds += SceneCollector.Ctx.Since(ti);
        return true;
    }

    /// <summary>Revit'in eleman sürümü; bilinmiyorsa boş.</summary>
    internal static Guid VersionOf(Element e)
    {
        try { return e.VersionGuid; } catch { return Guid.Empty; }
    }

    /// <summary>Geçiş sonu: izolasyon/kaplama → taşıyıcısının sahne no'su (çakışmada aynı parça sayılsın).</summary>
    public void Finish()
    {
        var scene = _c.Scene;
        foreach (var (id, host) in _pendingHost)
            if (_sceneId.TryGetValue(host, out var h)) scene.ElemCanon[(int)id - 1] = h;
        _pendingHost.Clear();
        foreach (var (id, other) in _pendingConn)
            if (_sceneId.TryGetValue(other, out var o) && o != id) scene.Connected.Add(SceneData.PairKey(id, o));
        _pendingConn.Clear();
    }

    void ReadConnections(Element e)
    {
        var set = Connectors(e);
        if (set == null) return;
        try
        {
            foreach (Connector c in set)
            {
                try
                {
                    if (!c.IsConnected) continue;
                    foreach (Connector r in c.AllRefs)
                        if (r.Owner is { } o && o.Id != e.Id) _pendingConn.Add((_id, o.Id.Value));
                }
                catch { /* bazı connector türleri (mantıksal) AllRefs desteklemez */ }
            }
        }
        catch { }
    }

    // ---- ikinci adım: eleman bilgisi --------------------------------------------------------------------------------

    /// <summary>Hızlı sınıflandırma: boru/kanal sistem tipine bakılmaz — parametre okuması kaldırıldı (kullanıcı isteği 2026-10-07, büyütmede Revit takılıyordu). Sprinkler yangın, gerisi kategori.</summary>
    (SysColor color, int group, long? host) QuickClassify(Element e, BuiltInCategory bic)
    {
        long? host = null;
        if (e is InsulationLiningBase ins && _doc.GetElement(ins.HostElementId) is { } h)
        {
            host = h.Id.Value;
            bic = h.Category?.BuiltInCategory ?? bic;
        }
        if (bic == BuiltInCategory.OST_Sprinklers) return (SysColor.Fire, ClashGroup.PipeFire, host);
        if (PipeCats.Contains(bic)) return (SysColor.None, ClashGroup.PipeOther, host);
        if (DuctCats.Contains(bic)) return (SysColor.None, ClashGroup.DuctOther, host);
        var (c, g, _) = Classify(e, bic);
        return (c, g, host);
    }

    // ---- tüm model aktarımı (WebExportContext) için durum bilgisiz sınıflandırma ----------------------------------

    internal static bool IsExcluded(BuiltInCategory bic) => Excluded.Contains(bic);

    /// <summary>Çakışma grubu, "Detaylı" renk sınıfı ve izolasyon/kaplamanın taşıyıcısı — QuickClassify ile aynı kurallar
    /// (sistem tipi parametresi okunmaz).</summary>
    internal static (int group, byte detail, long? host) WebClass(Document doc, Element e, BuiltInCategory bic)
    {
        long? host = null;
        if (e is InsulationLiningBase ins && doc.GetElement(ins.HostElementId) is { } h)
        {
            host = h.Id.Value;
            bic = h.Category?.BuiltInCategory ?? bic;
        }
        var color = SysColor.None;
        int group;
        if (bic == BuiltInCategory.OST_Sprinklers) { color = SysColor.Fire; group = ClashGroup.PipeFire; }
        else if (PipeCats.Contains(bic)) group = ClashGroup.PipeOther;
        else if (DuctCats.Contains(bic)) group = ClashGroup.DuctOther;
        else if (ContainmentCats.Contains(bic)) group = ClashGroup.Containment;
        else if (ElectricalCats.Contains(bic)) group = ClashGroup.Electrical;
        else if (MechEquipCats.Contains(bic)) group = ClashGroup.MechEquipment;
        else if (bic is BuiltInCategory.OST_StructuralFraming or BuiltInCategory.OST_StructuralColumns) group = ClashGroup.Structure;
        else if (ArchCats.Contains(bic)) group = ClashGroup.Architecture;
        else group = ClashGroup.None;
        return (group, DetailOf(bic, color, group), host);
    }

    // ---- "Detaylı" ton rengi ---------------------------------------------------------------------------------------

    /// <summary>Tanınan tesisat sistemi rengi önce gelir; yoksa tesisat grubu, sonra kategori.</summary>
    static byte DetailOf(BuiltInCategory bic, SysColor color, int group)
    {
        if (color != SysColor.None) return (byte)color;
        switch (group)
        {
            case ClashGroup.PipeHeating: return Detail.PipeHeating;
            case ClashGroup.PipeDomestic: return Detail.PipeDomestic;
            case ClashGroup.PipeDrainage: return Detail.PipeDrainage;
            case ClashGroup.PipeCooling: case ClashGroup.PipeFire: case ClashGroup.PipeOther: return Detail.PipeOther;
            case ClashGroup.DuctSupply: case ClashGroup.DuctReturn: case ClashGroup.DuctOther: return Detail.DuctOther;
            case ClashGroup.Containment: return Detail.Metal;
        }
        switch (bic)
        {
            case BuiltInCategory.OST_Walls: case BuiltInCategory.OST_StackedWalls: case BuiltInCategory.OST_Cornices:
            case BuiltInCategory.OST_Reveals: case BuiltInCategory.OST_Parts:
                return Detail.Wall;
            case BuiltInCategory.OST_Floors: case BuiltInCategory.OST_Roofs: case BuiltInCategory.OST_RoofSoffit:
            case BuiltInCategory.OST_Fascia: case BuiltInCategory.OST_Gutter: case BuiltInCategory.OST_EdgeSlab: case BuiltInCategory.OST_Ramps:
                return Detail.Floor;
            case BuiltInCategory.OST_Ceilings: return Detail.Ceiling;
            case BuiltInCategory.OST_Doors: return Detail.Door;
            case BuiltInCategory.OST_Windows: case BuiltInCategory.OST_CurtainWallMullions: case BuiltInCategory.OST_CurtainWallPanels:
            case BuiltInCategory.OST_CurtaSystem:
                return Detail.Frame;
            case BuiltInCategory.OST_StructuralColumns: case BuiltInCategory.OST_StructuralFraming: case BuiltInCategory.OST_StructuralFoundation:
            case BuiltInCategory.OST_Columns: case BuiltInCategory.OST_StructuralTruss: case BuiltInCategory.OST_StructConnections:
                return Detail.Concrete;
            case BuiltInCategory.OST_Stairs: case BuiltInCategory.OST_StairsRuns: case BuiltInCategory.OST_StairsLandings:
            case BuiltInCategory.OST_StairsRailing: case BuiltInCategory.OST_Railings: case BuiltInCategory.OST_RailingTopRail:
            case BuiltInCategory.OST_RailingHandRail:
                return Detail.Stair;
            case BuiltInCategory.OST_Furniture: case BuiltInCategory.OST_FurnitureSystems: case BuiltInCategory.OST_Casework:
            case BuiltInCategory.OST_SpecialityEquipment: case BuiltInCategory.OST_Entourage: case BuiltInCategory.OST_Planting:
                return Detail.Furniture;
            case BuiltInCategory.OST_MechanicalEquipment: return Detail.MechEquipment;
            case BuiltInCategory.OST_PlumbingFixtures: return Detail.Sanitary;
            case BuiltInCategory.OST_ElectricalEquipment: return Detail.ElecEquipment;
            case BuiltInCategory.OST_LightingFixtures: case BuiltInCategory.OST_LightingDevices: return Detail.Lighting;
            case BuiltInCategory.OST_Topography: case BuiltInCategory.OST_Toposolid: case BuiltInCategory.OST_Site:
                return Detail.Site;
        }
        return ElectricalCats.Contains(bic) ? Detail.Devices : Detail.General;
    }

    // ---- sistem sınıflandırması ----------------------------------------------------------------------------------

    (SysColor color, int group, long? host) Classify(Element e, BuiltInCategory bic)
    {
        long? host = null;
        var src = e;
        if (e is InsulationLiningBase ins && _doc.GetElement(ins.HostElementId) is { } h)
        {
            // İzolasyon/kaplama, taşıdığı boru/kanalın rengini ve grubunu alır; çakışmada onun parçası sayılır.
            host = h.Id.Value;
            src = h;
            bic = h.Category?.BuiltInCategory ?? bic;
        }

        if (PipeCats.Contains(bic))
        {
            if (bic == BuiltInCategory.OST_Sprinklers) return (SysColor.Fire, ClashGroup.PipeFire, host);
            var (c, g) = SystemTypeInfo(src, BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM, pipe: true);
            return (c, g, host);
        }
        if (DuctCats.Contains(bic))
        {
            var (c, g) = SystemTypeInfo(src, BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM, pipe: false);
            return (c, g, host);
        }
        if (ContainmentCats.Contains(bic)) return (SysColor.None, ClashGroup.Containment, host);
        if (ElectricalCats.Contains(bic)) return (SysColor.None, ClashGroup.Electrical, host);
        if (MechEquipCats.Contains(bic)) return (SysColor.None, ClashGroup.MechEquipment, host);
        if (bic is BuiltInCategory.OST_StructuralFraming or BuiltInCategory.OST_StructuralColumns)
            return (SysColor.None, ClashGroup.Structure, host);
        if (ArchCats.Contains(bic)) return (SysColor.None, ClashGroup.Architecture, host);
        return (SysColor.None, ClashGroup.None, host);
    }

    (SysColor, int) SystemTypeInfo(Element e, BuiltInParameter bip, bool pipe)
    {
        ElementId typeId = ElementId.InvalidElementId;
        try { typeId = e.get_Parameter(bip)?.AsElementId() ?? ElementId.InvalidElementId; } catch { }
        if (typeId == ElementId.InvalidElementId) typeId = SystemTypeFromConnectors(e);
        string sysName = "";
        try { sysName = e.get_Parameter(BuiltInParameter.RBS_SYSTEM_NAME_PARAM)?.AsString() ?? ""; } catch { }

        if (typeId != ElementId.InvalidElementId && sysName.Length == 0 && _sysTypeInfo.TryGetValue(typeId.Value, out var cached))
            return cached;

        var st = _doc.GetElement(typeId) as MEPSystemType;
        var cls = st?.SystemClassification;
        string name = ((st?.Name ?? "") + " " + sysName).ToLowerInvariant();
        var res = pipe ? PipeInfo(cls, name) : DuctInfo(cls, name);
        if (typeId != ElementId.InvalidElementId && sysName.Length == 0) _sysTypeInfo[typeId.Value] = res;
        return res;
    }

    static ConnectorSet? Connectors(Element e)
    {
        try
        {
            return e switch
            {
                MEPCurve mc => mc.ConnectorManager?.Connectors,
                FamilyInstance fi => fi.MEPModel?.ConnectorManager?.Connectors,
                _ => null,
            };
        }
        catch { return null; }
    }

    internal static ElementId SystemTypeFromConnectors(Element e)
    {
        var set = Connectors(e);
        if (set == null) return ElementId.InvalidElementId;
        try
        {
            foreach (Connector c in set)
            {
                var sys = c.MEPSystem;
                if (sys != null) return sys.GetTypeId();
            }
        }
        catch { }
        return ElementId.InvalidElementId;
    }

    static bool Has(string s, params string[] keys)
    {
        foreach (var k in keys) if (s.Contains(k)) return true;
        return false;
    }

    static (SysColor, int) PipeInfo(MEPSystemClassification? cls, string name)
    {
        bool fireName = Has(name, "fire", "sprink", "yangın", "yangin", "hydrant", "hidrant");
        if (fireName || cls is MEPSystemClassification.FireProtectWet or MEPSystemClassification.FireProtectDry
            or MEPSystemClassification.FireProtectPreaction or MEPSystemClassification.FireProtectOther)
            return (SysColor.Fire, ClashGroup.PipeFire);
        bool coolName = Has(name, "chill", "chw", "cool", "soğut", "sogut", "condens", "kondens", "ccw");
        bool heatName = Has(name, "heat", "lthw", "mthw", "hthw", "ısıt", "isit", "kalorifer", "boiler", "kazan");
        if (coolName) return (SysColor.Cooling, ClashGroup.PipeCooling);
        if (cls is MEPSystemClassification.SupplyHydronic or MEPSystemClassification.ReturnHydronic)
            return heatName ? (SysColor.None, ClashGroup.PipeHeating) : (SysColor.Cooling, ClashGroup.PipeCooling);
        if (heatName) return (SysColor.None, ClashGroup.PipeHeating);
        if (cls is MEPSystemClassification.DomesticColdWater or MEPSystemClassification.DomesticHotWater)
            return (SysColor.None, ClashGroup.PipeDomestic);
        if (cls is MEPSystemClassification.Sanitary or MEPSystemClassification.Vent or MEPSystemClassification.Storm)
            return (SysColor.None, ClashGroup.PipeDrainage);
        return (SysColor.None, ClashGroup.PipeOther);
    }

    static (SysColor, int) DuctInfo(MEPSystemClassification? cls, string name)
    {
        if (cls == MEPSystemClassification.SupplyAir) return (SysColor.Supply, ClashGroup.DuctSupply);
        if (cls is MEPSystemClassification.ReturnAir or MEPSystemClassification.ExhaustAir) return (SysColor.Return, ClashGroup.DuctReturn);
        if (Has(name, "supply", "fresh", "outside air", "üfleme", "ufleme", "taze", "besleme")) return (SysColor.Supply, ClashGroup.DuctSupply);
        if (Has(name, "return", "exhaust", "extract", "emiş", "emis", "dönüş", "donus", "egzoz", "atık", "atik"))
            return (SysColor.Return, ClashGroup.DuctReturn);
        return (SysColor.None, ClashGroup.DuctOther);
    }

    // ---- geometri ------------------------------------------------------------------------------------------------

    void Walk(GeometryElement ge, int depth)
    {
        foreach (GeometryObject o in ge)
        {
            if (SkipStyle(o.GraphicsStyleId)) continue;
            switch (o)
            {
                case Solid s when s.Faces.Size > 0: AddSolid(s); break;
                case GeometryInstance gi when depth < 10:
                    var g = gi.GetInstanceGeometry();
                    if (g != null) Walk(g, depth + 1);
                    break;
                case Mesh m when m.NumTriangles > 0: AddMesh(m); break;
            }
        }
    }

    bool SkipStyle(ElementId id)
    {
        if (id == ElementId.InvalidElementId) return false;
        if (_skipStyle.TryGetValue(id.Value, out var skip)) return skip;
        skip = _doc.GetElement(id) is GraphicsStyle gs
            && gs.GraphicsStyleCategory is { } gc
            && (gc.BuiltInCategory == BuiltInCategory.OST_LightingFixtureSource
                || gc.Parent?.BuiltInCategory == BuiltInCategory.OST_LightingFixtureSource);
        _skipStyle[id.Value] = skip;
        return skip;
    }

    bool IsGlass(ElementId id)
    {
        if (id == ElementId.InvalidElementId) return false;
        if (_glass.TryGetValue(id.Value, out var g)) return g;
        g = _doc.GetElement(id) is Material m && m.Transparency >= 30;
        _glass[id.Value] = g;
        return g;
    }

    void AddSolid(Solid s)
    {
        // Kutunun tamamen dışında kalan katıları (ör. büyük bir ailenin uzak parçası) atla; gerisi bütün olarak alınır.
        BoundingBoxXYZ bb;
        try { bb = s.GetBoundingBox(); } catch { return; }
        if (bb == null) return;
        double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
        foreach (var c in BoxResolver.Corners(bb.Min, bb.Max))
        {
            var p = _toLocal.OfPoint(bb.Transform.OfPoint(c));
            x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z);
            x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
        }
        if (x1 < _x0 || x0 > _x1 || y1 < _y0 || y0 > _y1 || z1 < _z0 || z0 > _z1) return;

        foreach (Face f in s.Faces)
        {
            var tone = IsGlass(f.MaterialElementId) ? Tone.Glass : _tone;
            long tt = Stopwatch.GetTimestamp();
            Mesh m;
            try { m = f.Triangulate(); } catch { continue; }
            if (m != null && m.NumTriangles > 0) EmitFace(f, m, tone);
            _c.TriSeconds += SceneCollector.Ctx.Since(tt);
        }
        long te = Stopwatch.GetTimestamp();
        var edges = _c.Scene.Edges;
        foreach (Edge e in s.Edges)
        {
            if (IsSmooth(e)) continue;
            IList<XYZ> pts;
            try { pts = e.Tessellate(); } catch { continue; }
            AddSnaps(e);
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                var a = _toLocal.OfPoint(pts[i]);
                var b = _toLocal.OfPoint(pts[i + 1]);
                edges.Add(new EdgeVertex { X = (float)a.X, Y = (float)a.Y, Z = (float)a.Z, Id = _id });
                edges.Add(new EdgeVertex { X = (float)b.X, Y = (float)b.Y, Z = (float)b.Z, Id = _id });
            }
        }
        _c.EdgeSeconds += SceneCollector.Ctx.Since(te);
        _emitted = true;
    }

    /// <summary>Ölçü yakalama noktaları: kenarın iki ucu (köşe), ortası, yaysa merkezi (boru/kanal ucu → eksen noktası).</summary>
    void AddSnaps(Edge e)
    {
        Curve c;
        try { c = e.AsCurve(); } catch { return; }
        if (c == null || !c.IsBound) return;
        var snaps = _c.Scene.Snaps;
        void S(XYZ p, byte kind)
        {
            var q = _toLocal.OfPoint(p);
            snaps.Add(new SnapPoint { X = (float)q.X, Y = (float)q.Y, Z = (float)q.Z, Id = _id, Kind = kind });
        }
        try
        {
            S(c.GetEndPoint(0), 0);
            S(c.GetEndPoint(1), 0);
            S(c.Evaluate(0.5, true), 1);
            if (c is Arc arc)
            {
                // Aynı merkez (borunun iki yarım yayı) art arda iki kez eklenmesin
                var q = _toLocal.OfPoint(arc.Center);
                int n = snaps.Count;
                bool dup = false;
                for (int i = Math.Max(0, n - 8); i < n; i++)
                {
                    var s = snaps[i];
                    if (s.Kind == 2 && s.Id == _id && Math.Abs(s.X - q.X) + Math.Abs(s.Y - q.Y) + Math.Abs(s.Z - q.Z) < 1e-4) { dup = true; break; }
                }
                if (!dup) S(arc.Center, 2);
            }
        }
        catch { /* yakalama noktası çıkmazsa ölçü yüzeye/kenara yine yapışır */ }
    }

    static bool IsSmooth(Edge e)
    {
        try
        {
            var f0 = e.GetFace(0);
            var f1 = e.GetFace(1);
            if (f0 == null || f1 == null) return false;
            // Hızlı yol: iki düzlemsel yüz → normalleri doğrudan karşılaştır (Revit'e yüzey sorgusu yok).
            if (f0 is PlanarFace p0 && f1 is PlanarFace p1) return p0.FaceNormal.DotProduct(p1.FaceNormal) > SmoothEdgeCos;
            var n0 = f0.ComputeNormal(e.EvaluateOnFace(0.5, f0));
            var n1 = f1.ComputeNormal(e.EvaluateOnFace(0.5, f1));
            return n0.DotProduct(n1) > SmoothEdgeCos;
        }
        catch { return false; }
    }

    /// <summary>Filtre disiplini (0 Mimari, 1 Statik, 2 Mekanik, 3 Elektrik). Önce bilinen kümeler, sonra enum adına göre
    /// (sürümler arası eklenen kategoriler de — ör. Plumbing Equipment — doğru başlığa düşsün); kalanlar Mimari.</summary>
    static byte Discipline(BuiltInCategory bic)
    {
        if (Structure.Contains(bic)) return 1;
        if (ContainmentCats.Contains(bic) || ElectricalCats.Contains(bic)) return 3;
        if (PipeCats.Contains(bic) || DuctCats.Contains(bic) || MechEquipCats.Contains(bic)) return 2;
        var n = bic.ToString();
        if (n.Contains("Struct") || n.Contains("Rebar") || n.Contains("Truss") || n.Contains("Stiffener")) return 1;
        if (n.Contains("Electric") || n.Contains("Lighting") || n.Contains("CableTray") || n.Contains("Conduit") || n.Contains("Wire")
            || n.Contains("FireAlarm") || n.Contains("Data") || n.Contains("Communication") || n.Contains("Security")
            || n.Contains("NurseCall") || n.Contains("Telephone") || n.Contains("Audio") || n.Contains("Switch")) return 3;
        if (n.Contains("Pipe") || n.Contains("Duct") || n.Contains("Plumbing") || n.Contains("Mechanical") || n.Contains("Sprinkler")
            || n.Contains("HVAC") || n.Contains("Fabrication") || n.Contains("MEPAncillar") || n.Contains("Hanger")) return 2;
        return 0;
    }

    /// <summary>Anlık etiket için kısa boyut: Revit'in hesapladığı boyut (boru/kanal/tava/conduit ve fittingleri),
    /// yoksa genişlik × yükseklik. Proje birimiyle biçimli (AsValueString). Bulunamazsa "".</summary>
    string Label(Element e, Category cat)
    {
        string type = _doc.GetElement(e.GetTypeId()) is ElementType et
            ? (string.IsNullOrEmpty(et.FamilyName) ? et.Name : $"{et.FamilyName}: {et.Name}")
            : e.Name;
        string s = $"{cat.Name}: {type}  ·  ID {e.Id.Value}";
        return _linkName != null ? $"{s}  ·  {L.T("bağlı", "link")}: {_linkName}" : s;
    }

    void EmitFace(Face f, Mesh m, Tone tone)
    {
        int n = m.Vertices.Count;
        var pts = new P3[n];
        for (int i = 0; i < n; i++) pts[i] = P(_toLocal.OfPoint(m.Vertices[i]));
        int tc = m.NumTriangles;
        var idx = new int[tc * 3];
        for (int t = 0; t < tc; t++)
        {
            var tri = m.get_Triangle(t);
            idx[3 * t] = (int)tri.get_Index(0);
            idx[3 * t + 1] = (int)tri.get_Index(1);
            idx[3 * t + 2] = (int)tri.get_Index(2);
        }

        // Yön: üçgen sarımı yüzün dış normaline uymuyorsa çevir. GPU kesit yüzlerini (poşe) arka yüzlerden ürettiği
        // için sarımın dışa bakması önemli.
        V3? refN = null;
        if (f is PlanarFace pf) refN = V(_toLocal.OfVector(pf.FaceNormal));
        else
        {
            try
            {
                var c = (m.Vertices[idx[0]] + m.Vertices[idx[1]] + m.Vertices[idx[2]]) / 3.0;
                var ir = f.Project(c);
                if (ir != null) refN = V(_toLocal.OfVector(f.ComputeNormal(ir.UVPoint)));
            }
            catch { /* yön bilinmiyor — sarımı olduğu gibi kullan */ }
        }
        if (refN is { } rn)
        {
            for (int t = 0; t < tc; t++)
            {
                var tn = TriNormal(pts[idx[3 * t]], pts[idx[3 * t + 1]], pts[idx[3 * t + 2]]);
                if (tn.LengthSquared < 1e-18) continue;
                if (V3.DotProduct(tn, rn) < 0)
                    for (int k = 0; k < tc; k++) (idx[3 * k + 1], idx[3 * k + 2]) = (idx[3 * k + 2], idx[3 * k + 1]);
                break;
            }
        }

        // Normaller: düzlemsel yüzde tek normal; eğrisel yüzde yüz içinde yumuşatılmış (borular yuvarlak görünür).
        var nrm = new V3[n];
        if (f is PlanarFace && refN is { } pn)
        {
            for (int i = 0; i < n; i++) nrm[i] = pn;
        }
        else
        {
            for (int t = 0; t < tc; t++)
            {
                int a = idx[3 * t], b = idx[3 * t + 1], c = idx[3 * t + 2];
                var tn = TriNormal(pts[a], pts[b], pts[c]);
                nrm[a] += tn; nrm[b] += tn; nrm[c] += tn;
            }
            for (int i = 0; i < n; i++)
            {
                if (nrm[i].LengthSquared > 1e-24) nrm[i].Normalize();
                else nrm[i] = refN ?? new V3(0, 0, 1);
            }
        }

        uint baseIdx = (uint)_c.Scene.Vertices.Count;
        for (int i = 0; i < n; i++) AddVertex(pts[i], nrm[i], tone);
        var list = tone == Tone.Glass ? _c.Scene.Glass : _c.Scene.Opaque;
        foreach (var i in idx) list.Add(baseIdx + (uint)i);
    }

    void AddMesh(Mesh m)
    {
        var tone = IsGlass(m.MaterialElementId) ? Tone.Glass : _tone;
        var list = tone == Tone.Glass ? _c.Scene.Glass : _c.Scene.Opaque;
        for (int t = 0; t < m.NumTriangles; t++)
        {
            var tri = m.get_Triangle(t);
            var a = P(_toLocal.OfPoint(tri.get_Vertex(0)));
            var b = P(_toLocal.OfPoint(tri.get_Vertex(1)));
            var c = P(_toLocal.OfPoint(tri.get_Vertex(2)));
            var n = TriNormal(a, b, c);
            if (n.LengthSquared < 1e-24) continue;
            n.Normalize();
            uint bi = (uint)_c.Scene.Vertices.Count;
            AddVertex(a, n, tone); AddVertex(b, n, tone); AddVertex(c, n, tone);
            list.Add(bi); list.Add(bi + 1); list.Add(bi + 2);
        }
        _emitted = true;
    }

    void AddVertex(P3 p, V3 n, Tone tone)
    {
        _c.Scene.Vertices.Add(new SurfVertex
        {
            X = (float)p.X, Y = (float)p.Y, Z = (float)p.Z,
            NX = Pack(n.X), NY = Pack(n.Y), NZ = Pack(n.Z),
            Tone = (short)tone, Id = _id,
        });
    }

    static short Pack(double v) => (short)Math.Round(Math.Clamp(v, -1, 1) * 32767);
    static V3 TriNormal(P3 a, P3 b, P3 c) => V3.CrossProduct(b - a, c - a);
    static P3 P(XYZ p) => new(p.X, p.Y, p.Z);
    static V3 V(XYZ v) => new(v.X, v.Y, v.Z);
}

/// <summary>Ölçü yazısı: projenin uzunluk birimi ve hassasiyeti (Proje Birimleri → Uzunluk). Biçimleyici Revit'e
/// dokunmaz (çarpan/sembol toplama anında alınır) → pencerede API bağlamı dışında güvenle çağrılır.</summary>
static class LengthFormat
{
    public static Func<double, string> Make(Document doc)
    {
        try
        {
            var fo = doc.GetUnits().GetFormatOptions(SpecTypeId.Length);
            var u = fo.GetUnitTypeId();
            double acc = fo.Accuracy > 0 ? fo.Accuracy : 1;
            if (u == UnitTypeId.FeetFractionalInches || u == UnitTypeId.FractionalInches)
            {
                // Hassasiyet görüntü biriminde: ft-in'de FEET (1/16" = 1/192 ft), kesirli inçte inç → inç adımına çevir
                bool feet = u == UnitTypeId.FeetFractionalInches;
                double step = feet ? acc * 12 : acc;
                if (step <= 0 || step > 12) step = 1.0 / 16;
                return ft => FeetInches(ft, step, feet);
            }
            double f = UnitUtils.ConvertFromInternalUnits(1.0, u);
            string sym =
                u == UnitTypeId.Millimeters ? "mm" : u == UnitTypeId.Centimeters ? "cm" : u == UnitTypeId.Decimeters ? "dm" :
                u == UnitTypeId.Meters || u == UnitTypeId.MetersCentimeters ? "m" :
                u == UnitTypeId.Feet ? "ft" : u == UnitTypeId.Inches ? "in" : "";
            int dec = Math.Clamp((int)Math.Ceiling(-Math.Log10(acc) - 1e-9), 0, 4);
            var ci = System.Globalization.CultureInfo.CurrentCulture;
            return ft => (ft * f).ToString("N" + dec, ci) + (sym.Length > 0 ? " " + sym : "");
        }
        catch
        {
            var ci = System.Globalization.CultureInfo.CurrentCulture;
            return ft => (ft * 304.8).ToString("N0", ci) + " mm";
        }
    }

    static string FeetInches(double ft, double stepIn, bool feet)
    {
        bool neg = ft < 0;
        double inches = Math.Round(Math.Abs(ft) * 12 / stepIn) * stepIn;
        int whole = (int)Math.Floor(inches + 1e-9);
        double frac = inches - whole;
        int den = (int)Math.Round(1 / stepIn), num = (int)Math.Round(frac * den);
        while (num > 0 && num % 2 == 0 && den % 2 == 0) { num /= 2; den /= 2; }
        string fr = num > 0 ? $" {num}/{den}" : "";
        string s = feet ? $"{whole / 12}' - {whole % 12}{fr}\"" : $"{whole}{fr}\"";
        return neg ? "-" + s : s;
    }
}
