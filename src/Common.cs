using System.Globalization;
using System.Linq;
using System.Reflection;

namespace Smart3DView;

static class L
{
    public static readonly bool Tr = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "tr";
    public static string T(string tr, string en) => Tr ? tr : en;
}

static class AddinVersion
{
    static readonly Assembly Asm = typeof(AddinVersion).Assembly;

    public static string Version { get; } = Asm.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    public static string BuildTime { get; } = Asm.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "BuildTime")?.Value ?? "?";

    public static string Text => $"v{Version} · {BuildTime}";
}

/// <summary>Revit'ten okuma sürerken pencere ile Revit tarafı arasındaki bağ (ikisi de aynı iş parçacığında).</summary>
sealed class ReadControl
{
    /// <summary>Esc → true; bir sonraki dilimde okuma bırakılır.</summary>
    public volatile bool Cancel;
    /// <summary>Okunacak yeni eleman sayısı ve tahmini süre (sn) → devam edilsin mi? null: sorulmaz.</summary>
    public System.Func<int, double, bool>? Confirm;
    /// <summary>Okunan, toplam.</summary>
    public System.Action<int, int>? Progress;
    /// <summary>O an okunan model ve son yavaş eleman notu (teşhis: hangi bağlı model ağır — 2026-10-08).</summary>
    public System.Action<string, string?>? Detail;
}

/// <summary>Pencerenin Revit'ten istediği işler (Revit türleri içermez; test düzeneği null verir).</summary>
interface IViewerHost
{
    /// <summary>Aynı çerçevede yeni kutu sınırlarıyla geometriyi okur. append verilirse onun elemanları korunur ve
    /// yalnız henüz okunmamış elemanlar eklenir (kutu büyütme hızlı olsun); null ise her şey baştan okunur (Yenile).</summary>
    /// <param name="ctl">Dilimli okuma: büyük alanda onay, ilerleme ve iptal (Esc). null → tek seferde.</param>
    /// <param name="changed">append ile: Revit'te değişen eleman no'ları. Silinen/değişenler append'den çıkarılır, yoksa
    /// yenileri eklenirken eskileri de kalıyordu (kullanıcı raporu 2026-12-28).</param>
    void Recollect(object context, double[] min, double[] max, System.Action<SceneData?, string?> done, SceneData? append = null, ReadControl? ctl = null,
        System.Collections.Generic.IReadOnlyCollection<long>? changed = null);

    /// <summary>Sahnedeki elemanların tesisat sistemini ve rengini okur (okunmamış olanları; SystemsStale ise hepsini).
    /// Sonuç doğrudan sahneye yazılır. done(null) tamam, yoksa hata/iptal metni.</summary>
    void ReadSystems(object context, SceneData scene, System.Action<string?> done, ReadControl? ctl = null);

    /// <summary>Yenile: yalnız değişenleri yansıtır. Ana modelde <paramref name="changed"/> elemanları (ve onlara bağlı
    /// izolasyon/sprinkler) sahneden çıkarılıp yeniden okunur; bağlı modeller yalnız yeniden yüklenmiş, kaldırılmış,
    /// taşınmış ya da yeni eklenmişse okunur. Kalan her şey olduğu gibi korunur.</summary>
    void Refresh(object context, SceneData current, System.Collections.Generic.IReadOnlyCollection<long> changed, double[] min, double[] max,
        System.Action<SceneData?, string?> done, ReadControl? ctl = null);

    /// <summary>PNG'yi Revit'e görüntü görünümü (Renderings) olarak ekler.</summary>
    void SaveImage(object context, string pngPath, System.Action<string> done);

    /// <summary>Bağlamın bu belgeden okunup okunmadığı (Revit'te model değişince "Yenile" düğmesini uyarmak için).</summary>
    bool IsFromDoc(object context, object doc);

    /// <summary>Elemanı Revit'te seç ve göster (yalnız ana modeldeki elemanlar).</summary>
    void ShowInRevit(object context, SceneData scene, uint sceneId, System.Action<string?> done);
}

/// <summary>Revit modelindeki değişiklik bildirimi (App, DocumentChanged'den çağırır). Pencere Revit türü bilmeden dinler.</summary>
static class ModelWatch
{
    /// <summary>Belge ve eklenen/değişen/silinen eleman no'ları (Revit ElementId değeri).</summary>
    public static event System.Action<object, System.Collections.Generic.IReadOnlyCollection<long>>? Changed;
    public static void Raise(object doc, System.Collections.Generic.IReadOnlyCollection<long> ids) => Changed?.Invoke(doc, ids);
}

static class Product
{
    public const string Name = "Smart3DView";
    /// <summary>Smart3DView Web görüntüleyicisi (.glb dosyasını tarayıcıda yerelde açar).</summary>
    public const string WebViewerUrl = "https://ertugrulayg-blip.github.io/smart3dview-web/viewer/";
}
