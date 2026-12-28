using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace Smart3DView;

/// <summary>Bir sahnenin Revit tarafı: hangi belge/görünüm/çerçeveden okunduğu (yeniden okuma ve görüntü kaydı için).</summary>
sealed class RevitContext
{
    public readonly Document Doc;
    public readonly ElementId ViewId;
    public readonly ClipBox Box;
    public RevitContext(Document doc, ElementId viewId, ClipBox box) { Doc = doc; ViewId = viewId; Box = box; }
}

/// <summary>Modeless pencere Revit API'sini doğrudan çağıramaz; istekler kuyruğa alınır ve Revit uygun olduğunda
/// ExternalEvent ile ana iş parçacığında çalıştırılır. Olay App.OnStartup'ta bir kez oluşturulur (yerel değişkende
/// tutulan ExternalEvent toplanıp hiç çalışmayabiliyor).</summary>
sealed class RevitBridge : IExternalEventHandler
{
    static readonly Queue<Action<UIApplication>> Pending = new();
    public static ExternalEvent? Event;

    public static void Post(Action<UIApplication> action)
    {
        Pending.Enqueue(action);
        Event?.Raise();
    }

    /// <summary>Her çağrıda TEK iş: sıradaki iş Revit bir sonraki boşta kaldığında çalışır → arada Revit ve
    /// Smart3DView penceresi (aynı iş parçacığı) mesajlarını işler, ön yükleme dilimleri gezinmeyi dondurmaz.</summary>
    public void Execute(UIApplication app)
    {
        if (Pending.Count == 0) return;
        var a = Pending.Dequeue();
        try { a(app); }
        catch (Exception ex) { TaskDialog.Show(Product.Name, ex.Message); }
        if (Pending.Count > 0) Event?.Raise();
    }

    public string GetName() => Product.Name;
}

sealed class RevitHost : IViewerHost
{
    public static readonly RevitHost Instance = new();

    const double SliceSeconds = 0.1;   // bir dilimde en fazla bu kadar okunur, sonra Revit'e (ve pencereye) bırakılır
    const int ConfirmAbove = 3000;     // bundan çok yeni eleman varsa okumadan önce sorulur
    const double ConfirmSeconds = 20;  // ya da tahmini süre bundan uzunsa
    public void Recollect(object context, double[] min, double[] max, Action<SceneData?, string?> done, SceneData? append = null, ReadControl? ctl = null,
        IReadOnlyCollection<long>? changed = null)
    {
        var chg = new HashSet<long>(changed ?? Array.Empty<long>());
        var ctx = (RevitContext)context;
        string closed = L.T("Model kapatılmış.", "The model has been closed.");
        string cancelled = L.T("Okuma iptal edildi — kutu önceki alana döndü.", "Reading cancelled — the box is back to the loaded area.");
        RevitBridge.Post(_ =>
        {
            if (!ctx.Doc.IsValidObject) { done(null, closed); return; }
            var box = new ClipBox
            {
                Frame = ctx.Box.Frame,
                Min = new XYZ(min[0], min[1], min[2]),
                Max = new XYZ(max[0], max[1], max[2]),
                Source = ctx.Box.Source,
            };
            var view = ctx.Doc.GetElement(ctx.ViewId) as View;
            // Kutu büyütme: silinmiş/değişmiş elemanlar ve yeniden yüklenmiş bağlantılar önce çıkarılır (sonra yeni hâlleri okunur).
            if (append != null) append = Trim(ctx, view, append, chg).scene;
            // Kurulum yalnız eleman listesini çıkarır (hızlı) → sayıya göre sorulur, sonra dilim dilim okunur.
            var job = new SceneJob(ctx.Doc, view, box, append);
            // Tahmin: bu pencerenin gerçek okuma hızı (yeterli örnek yoksa ~2,6 ms/eleman — 8.465 eleman 22 sn).
            double per = append != null && append.CumRead >= 300 ? append.CumSeconds / append.CumRead : 0.0026;
            double est = job.Total * per;
            if (ctl?.Confirm != null && (job.Total >= ConfirmAbove || est >= ConfirmSeconds))
            {
                if (!ctl.Confirm(job.Total, est)) { done(null, cancelled); return; }
            }

            Run(job, ctx.Doc, ctl, cancelled, done, scene => scene.Context = new RevitContext(ctx.Doc, ctx.ViewId, box));
        });
    }

    public void Refresh(object context, SceneData current, IReadOnlyCollection<long> changed, double[] min, double[] max,
        Action<SceneData?, string?> done, ReadControl? ctl = null)
    {
        var ctx = (RevitContext)context;
        var chg = new HashSet<long>(changed);
        RevitBridge.Post(_ =>
        {
            if (!ctx.Doc.IsValidObject) { done(null, L.T("Model kapatılmış.", "The model has been closed.")); return; }
            var box = new ClipBox { Frame = ctx.Box.Frame, Min = new XYZ(min[0], min[1], min[2]), Max = new XYZ(max[0], max[1], max[2]), Source = ctx.Box.Source };
            var view = ctx.Doc.GetElement(ctx.ViewId) as View;
            var (trimmed, keep, reread, removed, linksRead) = Trim(ctx, view, current, chg);
            var job = new SceneJob(ctx.Doc, view, box, trimmed, (li, _) => li == null || !keep.Contains(li.Id.Value), reread);
            Run(job, ctx.Doc, ctl, L.T("Yenileme iptal edildi.", "Reload cancelled."), done, scene =>
            {
                scene.Context = new RevitContext(ctx.Doc, ctx.ViewId, box);
                scene.RefreshNote = L.T(
                    $"{job.Done} eleman okundu, {removed} eleman güncellendi/çıkarıldı" + (linksRead > 0 ? $", {linksRead} bağlı model yeniden okundu/kaldırıldı" : ", bağlı modellere dokunulmadı"),
                    $"{job.Done} element(s) read, {removed} updated/removed" + (linksRead > 0 ? $", {linksRead} linked model(s) re-read/removed" : ", linked models untouched"));
            });
        });
    }

    /// <summary>Artık geçerli olmayanlar çıkarılmış sahne (Yenile ve kutu büyütme ortak). DocumentChanged bildirimine tek
    /// başına güvenilmez: sahnedeki her ana model elemanı gerçekten duruyor mu diye bakılır ve Revit'in eleman sürümü
    /// karşılaştırılır (merkezle eşitleme / Reload Latest ile gelen değişiklikler; sürüm kayıt/eşitlemede değişir).</summary>
    static (SceneData scene, HashSet<long> keepLinks, HashSet<long> reread, int removed, int linksRead) Trim(
        RevitContext ctx, View? view, SceneData current, HashSet<long> chg)
    {
        ElementId? viewId = view is View3D v3 && !v3.IsTemplate ? view.Id : null;

        // Bağlı modeller: yeniden yüklenen (belge değişir), kaldırılan/boşaltılan, taşınan (örnek değişti) ya da
        // yeni eklenen bağlantı baştan okunur; diğerlerine dokunulmaz.
        var links = new Dictionary<long, RevitLinkInstance>();
        var lc = viewId != null ? new FilteredElementCollector(ctx.Doc, viewId) : new FilteredElementCollector(ctx.Doc);
        foreach (RevitLinkInstance li in lc.OfClass(typeof(RevitLinkInstance))) links[li.Id.Value] = li;
        var dropDocs = new HashSet<int>();
        var keep = new HashSet<long>();
        int hostDoc = -1;
        for (int k = 0; k < current.DocKeys.Count; k++)
        {
            long key = current.DocKeys[k];
            if (key == -1) { hostDoc = k; continue; }
            bool same = links.TryGetValue(key, out var li) && !chg.Contains(key) && li.GetLinkDocument() is { } ld
                && current.Docs[k] is Document od && od.IsValidObject && od.Equals(ld);
            if (same) keep.Add(key); else dropDocs.Add(k);
        }
        int linksRead = 0;   // yeniden okunan + kaldırılan bağlı modeller
        foreach (var key in links.Keys) if (!keep.Contains(key)) linksRead++;
        foreach (int k in dropDocs) if (!links.ContainsKey(current.DocKeys[k])) linksRead++;

        // Ana model: silinen/değişen elemanlar + onlara bağlı olanlar (izolasyon, sprinkler bağlantısı) çıkarılır ve yeniden okunur.
        var drop = new HashSet<uint>();
        var reread = new HashSet<long>(chg);
        if (hostDoc >= 0)
        {
            for (int i = 0; i < current.ElemRevitId.Count; i++)
            {
                if (current.ElemDoc[i] != hostDoc) continue;
                long rid = current.ElemRevitId[i];
                bool gone = chg.Contains(rid);
                if (!gone)
                {
                    var e = ctx.Doc.GetElement(new ElementId(rid));
                    if (e == null) gone = true;
                    else if (current.ElemVer[i] != Guid.Empty && DocPass.VersionOf(e) is var ver && ver != Guid.Empty && ver != current.ElemVer[i]) gone = true;
                }
                if (gone) { drop.Add((uint)i + 1); reread.Add(rid); }
            }
            var dep = new List<uint>();
            for (int i = 0; i < current.ElemCanon.Count; i++)
                if (drop.Contains(current.ElemCanon[i]) && !drop.Contains((uint)i + 1)) dep.Add((uint)i + 1);
            foreach (var pk in current.Connected)
            {
                uint a = (uint)(pk >> 32), b = (uint)pk;
                if (drop.Contains(a) && !drop.Contains(b)) dep.Add(b);
                else if (drop.Contains(b) && !drop.Contains(a)) dep.Add(a);
            }
            foreach (var id in dep)
            {
                drop.Add(id);
                if (current.ElemDoc[(int)id - 1] == hostDoc) reread.Add(current.ElemRevitId[(int)id - 1]);
            }
        }

        var scene = current.CloneWithout(drop, dropDocs);
        // Filtre, sistem tipi ya da görünümün kendisi değiştiyse sistem renkleri baştan okunur.
        foreach (long id in chg)
        {
            if (id != ctx.ViewId.Value && ctx.Doc.GetElement(new ElementId(id)) is not (FilterElement or MEPSystemType)) continue;
            scene.SystemsStale = true;
            break;
        }
        return (scene, keep, reread, drop.Count, linksRead);
    }

    public void ReadSystems(object context, SceneData scene, Action<string?> done, ReadControl? ctl = null)
    {
        var ctx = (RevitContext)context;
        SystemReader? reader = null;
        void Next(UIApplication _)
        {
            if (!ctx.Doc.IsValidObject) { done(L.T("Model kapatılmış.", "The model has been closed.")); return; }
            if (ctl?.Cancel == true) { done(L.T("Sistemlerin okunması iptal edildi.", "Reading the systems was cancelled.")); return; }
            bool finished;
            try
            {
                reader ??= new SystemReader(ctx.Doc.GetElement(ctx.ViewId) as View, scene);
                finished = reader.Step(SliceSeconds);
            }
            catch (Exception ex) { done(ex.Message); return; }
            if (finished) { done(null); return; }
            ctl?.Progress?.Invoke(reader.Done, reader.Total);
            RevitBridge.Post(Next);
        }
        RevitBridge.Post(Next);
    }

    /// <summary>İşi dilim dilim yürütür: her dilimden sonra Revit'e bırakır, ilerlemeyi bildirir, iptale bakar.</summary>
    static void Run(SceneJob job, Document doc, ReadControl? ctl, string cancelled, Action<SceneData?, string?> done, Action<SceneData> complete)
    {
        if (ctl != null) job.StartWatch();
        void Next(UIApplication _)
        {
            if (!doc.IsValidObject) { job.Dispose(); done(null, L.T("Model kapatılmış.", "The model has been closed.")); return; }
            if (ctl?.Cancel == true) { job.Dispose(); done(null, cancelled); return; }
            bool finished;
            try { finished = job.Step(ctl == null ? double.PositiveInfinity : SliceSeconds); }
            catch (Exception ex) { job.Dispose(); done(null, ex.Message); return; }
            if (!finished)
            {
                ctl?.Progress?.Invoke(job.Done, job.Total);
                ctl?.Detail?.Invoke(job.CurrentModel, job.SlowNote);
                RevitBridge.Post(Next);   // sıradaki dilim Revit bir sonraki boşta kaldığında
                return;
            }
            complete(job.Result);
            done(job.Result, null);
        }
        Next(null!);
    }


    public void ShowInRevit(object context, SceneData scene, uint sceneId, Action<string?> done)
    {
        RevitBridge.Post(app =>
        {
            int i = (int)sceneId - 1;
            if (i < 0 || i >= scene.ElemRevitId.Count) { done("?"); return; }
            if (scene.ElemDoc[i] != 0) { done(L.T("Bağlı modeldeki eleman Revit'te seçilemez.", "Elements of linked models cannot be selected in Revit.")); return; }
            var uidoc = app.ActiveUIDocument;
            if (uidoc == null || scene.Docs[0] is not Document d || !uidoc.Document.Equals(d)) { done(L.T("Bu modeli Revit'te etkin pencere yapın.", "Make this model the active window in Revit.")); return; }
            var id = new ElementId(scene.ElemRevitId[i]);
            if (d.GetElement(id) == null) { done(L.T("Eleman artık yok — Yenile.", "The element no longer exists — Reload.")); return; }
            var ids = new List<ElementId> { id };
            uidoc.Selection.SetElementIds(ids);
            try { uidoc.ShowElements(ids); } catch { }
            done(null);
        });
    }

    public bool IsFromDoc(object context, object doc) => context is RevitContext c && doc is Document d && c.Doc.IsValidObject && c.Doc.Equals(d);
    public void SaveImage(object context, string pngPath, Action<string> done)
    {
        var ctx = (RevitContext)context;
        RevitBridge.Post(_ =>
        {
            if (!ctx.Doc.IsValidObject) { done(L.T("Model kapatılmış.", "The model has been closed.")); return; }
            string name = $"{Product.Name} - {DateTime.Now:yyyy-MM-dd HH.mm.ss}";
            using var t = new Transaction(ctx.Doc, Product.Name + L.T(" görüntü", " image"));
            t.Start();
            // Render penceresindeki "Save to Project" ile aynı tür: Proje Tarayıcısı'nda Renderings altında görünür.
            var view = ImageView.Create(ctx.Doc, new ImageTypeOptions(pngPath, false, ImageTypeSource.Import));
            try { view.Name = name; } catch { /* ad çakışırsa Revit'in verdiği ad kalsın */ }
            t.Commit();
            done(L.T($"Görüntü kaydedildi: Proje Tarayıcısı → Renderings → \"{view.Name}\"",
                     $"Image saved: Project Browser → Renderings → \"{view.Name}\""));
        });
    }
}
