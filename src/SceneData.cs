using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Smart3DView;

/// <summary>Ton grupları — paletteki temel gri bu gruplara göre hafifçe açılıp koyulaşır.</summary>
enum Tone { General, Horizontal, Structure, Mep, Glass, Cut }

/// <summary>"Renkli" tonda kullanılan sistem rengi (gölgelendiricideki uClass dizisinin indeksi).</summary>
enum SysColor : byte { None = 0, Cooling = 1, Fire = 2, Supply = 3, Return = 4 }

/// <summary>Çakışma grubu: yalnız FARKLI gruplardaki elemanlar arasında çakışma aranır
/// (boru–dirsek, kaplin–dirsek gibi aynı tesisatın parçaları birbirini işaretlemez).</summary>
static class ClashGroup
{
    public const int None = 0,
        PipeCooling = 1, PipeHeating = 2, PipeFire = 3, PipeDomestic = 4, PipeDrainage = 5, PipeOther = 6,
        DuctSupply = 10, DuctReturn = 11, DuctOther = 12,
        Containment = 20, Electrical = 21, MechEquipment = 30, Structure = 40,
        Architecture = 50;   // duvar, döşeme, çatı, tavan, merdiven (2026-10-09) — web görüntüleyicideki ARCH_GROUP ile aynı
}

/// <summary>"Detaylı renkli" tonda eleman rengi (gölgelendiricideki uDetail dizisinin indeksi, en çok 63).
/// 1–4 SysColor ile aynı; tesisat sistemi tanınmazsa grup/kategori rengi.</summary>
static class Detail
{
    public const byte General = 0,
        Cooling = 1, Fire = 2, Supply = 3, Return = 4,
        PipeHeating = 5, PipeDomestic = 6, PipeDrainage = 7, PipeOther = 8, DuctOther = 9, Metal = 10,
        Wall = 11, Floor = 12, Ceiling = 13, Door = 14, Frame = 15, Concrete = 16, Stair = 17, Furniture = 18,
        MechEquipment = 19, ElecEquipment = 20, Lighting = 21, Devices = 22, Sanitary = 23, Site = 24,
        Count = 25;
}

/// <summary>GPU köşe biçimi (24 bayt): konum, normal (short, normalize), ton, eleman no (1 tabanlı).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
struct SurfVertex
{
    public float X, Y, Z;
    public short NX, NY, NZ, Tone;
    public uint Id;
}

/// <summary>Kenar çizgisi köşesi (16 bayt).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
struct EdgeVertex
{
    public float X, Y, Z;
    public uint Id;
}

/// <summary>Ölçü yakalama noktası (kutu-yerel feet). Kind: 0 köşe/uç, 1 kenar ortası, 2 yay merkezi (boru ekseni).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
struct SnapPoint
{
    public float X, Y, Z;
    public uint Id;
    public byte Kind;
}

/// <summary>Kutu-yerel koordinatlarda (feet, merkez = 0) hazır sahne. Revit'e bağımlı değil; pencere bunu çizer.</summary>
sealed class SceneData
{
    public readonly List<SurfVertex> Vertices = new();
    public readonly List<uint> Opaque = new();     // üçgen indisleri (opak + kesit)
    public readonly List<uint> Glass = new();      // saydam üçgenler en son çizilir
    public readonly List<EdgeVertex> Edges = new(); // ardışık çiftler = doğru parçaları
    public readonly List<string> Labels = new();   // Labels[id-1] = "Kategori: Aile: Tip · id"

    // Eleman başına (indeks = id-1) sistem bilgisi — "Renkli" ton ve çakışma denetimi için.
    public readonly List<byte> ElemColor = new();  // SysColor
    public readonly List<byte> ElemDetail = new(); // Detail — "Detaylı" tonda rengi
    public readonly List<int> ElemGroup = new();   // ClashGroup; 0 = çakışma denetimine girmez
    public readonly List<uint> ElemCanon = new();  // izolasyon → taşıdığı boru/kanal (yoksa kendisi)
    public readonly HashSet<ulong> Connected = new(); // connector ile birbirine bağlı eleman çiftleri (PairKey)
    public readonly List<SnapPoint> Snaps = new(); // ölçü yakalama: köşe, kenar ortası, yay merkezi

    // Filtre / özellikler / anlık etiket (indeks = id-1)
    public readonly List<string> CatNames = new();   // sahnedeki Revit kategori adları (filtre listesi)
    public readonly List<byte> CatDisc = new();      // kategori disiplini: 0 Mimari, 1 Statik, 2 Mekanik, 3 Elektrik
    public readonly List<ushort> ElemCat = new();    // → CatNames indeksi
    public readonly List<long> ElemRevitId = new();  // Revit ElementId değeri (kendi belgesinde)
    public readonly List<string> ElemUid = new();    // Revit UniqueId (kalıcı; web'de ayar/yorum eşlemesi için)
    public readonly List<byte> ElemDoc = new();      // → Docs indeksi (0 = ana model, sonrası bağlı modeller)
    public readonly List<object> Docs = new();       // Revit belgeleri (pencere türünü bilmez; Revit tarafı kullanır)
    public readonly List<long> DocKeys = new();      // Docs ile aynı sıra: -1 ana model, yoksa bağlantı örneğinin ElementId'si
    public readonly List<string> DocNames = new();   // Docs ile aynı sıra: dosya adı (sol üstteki model listesi)
    public readonly List<string> ElemTag = new();    // anlık etiket: kısa boyut ("300x100", "Ø50") — yoksa ""

    // Tesisat sistemi ("Sistem" tonu + sisteme göre gizleme, kullanıcı isteği 2026-12-28). Parametre okumak büyük alanda
    // Revit'i kasıyordu (2026-10-07) → geometriyle birlikte OKUNMAZ; ilk gerektiğinde SystemReader dilim dilim doldurur.
    public readonly List<int> ElemSys = new();       // -1 henüz okunmadı, 0 sistemi yok, k → SysNames[k-1]
    public readonly List<int> ElemSysRgb = new();    // görünüm filtresinin ya da sistem tipinin rengi (0xRRGGBB); -1 yok
    public readonly List<bool> ElemInsul = new();    // boru/kanal izolasyonu ya da kaplaması ("İzolasyonlar" satırı)
    /// <summary>"Sistem" tonunda sistemden ve filtreden bağımsız sabit renkler (kullanıcı isteği 2026-12-28).</summary>
    public const int PipeAccessoryRgb = 0x1F6FEB, MechEquipmentRgb = 0xE02323;
    public readonly List<string> SysNames = new();   // sistem tipi adları (aynı ad bütün modellerde tek satır)
    public readonly List<int> SysRgb = new();        // SysNames ile aynı sıra: sistem tipine Revit'te atanmış renk; -1 yok
    /// <summary>Revit'te filtre / sistem tipi / görünüm değişti: eskiler gösterilmeye devam eder, hepsi yeniden okunur.</summary>
    public bool SystemsStale;
    public bool NeedsSystems => SystemsStale || ElemSys.Contains(-1);

    /// <summary>Revit'in eleman sürümü (VersionGuid): Yenile / kutu büyütmede olay bildirimi kaçmış değişiklikleri yakalar.</summary>
    public readonly List<System.Guid> ElemVer = new();

    void CopySystems(SceneData s)
    {
        s.SysNames.AddRange(SysNames); s.SysRgb.AddRange(SysRgb); s.SystemsStale = SystemsStale;
    }

    public int CatIndex(string name, byte disc = 0)
    {
        int i = CatNames.IndexOf(name);
        if (i < 0) { CatNames.Add(name); CatDisc.Add(disc); i = CatNames.Count - 1; }
        return i;
    }

    /// <summary>Uzunluk biçimi (feet → projenin uzunluk birimi, Revit tarafı ayarlar). Varsayılan mm.</summary>
    public System.Func<double, string> FormatLength = ft => (ft * 304.8).ToString("N0", System.Globalization.CultureInfo.CurrentCulture) + " mm";
    /// <summary>Kutu çerçevesinin dünya Z ekseni etrafındaki dönüşü (radyan): ölçüde X/Y kilidi PROJE eksenlerine göre.</summary>
    public double FrameAngle;

    /// <summary>Kutu büyütmede yeni elemanlar eklenecek kopya (pencere eskisini çizmeye devam ederken güvenle doldurulur).</summary>
    public SceneData CloneForAppend()
    {
        var s = new SceneData { FormatLength = FormatLength, FrameAngle = FrameAngle, Source = Source, CumSeconds = CumSeconds, CumRead = CumRead };
        s.Vertices.AddRange(Vertices); s.Opaque.AddRange(Opaque); s.Glass.AddRange(Glass); s.Edges.AddRange(Edges);
        s.Labels.AddRange(Labels); s.ElemColor.AddRange(ElemColor); s.ElemDetail.AddRange(ElemDetail); s.ElemGroup.AddRange(ElemGroup);
        s.ElemCanon.AddRange(ElemCanon); s.Connected.UnionWith(Connected); s.Snaps.AddRange(Snaps);
        s.CatNames.AddRange(CatNames); s.CatDisc.AddRange(CatDisc); s.ElemCat.AddRange(ElemCat); s.ElemRevitId.AddRange(ElemRevitId);
        CopySystems(s); s.ElemSys.AddRange(ElemSys); s.ElemSysRgb.AddRange(ElemSysRgb); s.ElemInsul.AddRange(ElemInsul); s.ElemVer.AddRange(ElemVer);
        s.ElemUid.AddRange(ElemUid); s.ElemDoc.AddRange(ElemDoc); s.Docs.AddRange(Docs); s.DocKeys.AddRange(DocKeys); s.DocNames.AddRange(DocNames); s.ElemTag.AddRange(ElemTag);
        return s;
    }

    /// <summary>Yenile (yalnız değişenler): verilen elemanlar (sahne no) ve modeller (Docs indeksi) çıkarılmış, eleman
    /// numaraları sıkıştırılmış kopya. Kalan elemanlar yeniden okunmaz; çıkarılanlar sonra Revit'ten eklenir.</summary>
    public SceneData CloneWithout(HashSet<uint> dropElems, HashSet<int> dropDocs)
    {
        int n = Labels.Count;
        var docMap = new int[Docs.Count];
        var s = new SceneData { FormatLength = FormatLength, FrameAngle = FrameAngle, Source = Source, CumSeconds = CumSeconds, CumRead = CumRead };
        for (int d = 0; d < Docs.Count; d++)
        {
            if (dropDocs.Contains(d)) { docMap[d] = -1; continue; }
            docMap[d] = s.Docs.Count;
            s.Docs.Add(Docs[d]); s.DocKeys.Add(DocKeys[d]); s.DocNames.Add(DocNames[d]);
        }
        var map = new uint[n + 1];   // eski no → yeni no (0 = çıkarıldı)
        for (int i = 0; i < n; i++)
        {
            uint id = (uint)i + 1;
            if (dropElems.Contains(id) || ElemDoc[i] >= docMap.Length || docMap[ElemDoc[i]] < 0) continue;
            map[id] = (uint)s.Labels.Count + 1;
            s.Labels.Add(Labels[i]); s.ElemColor.Add(ElemColor[i]); s.ElemDetail.Add(ElemDetail[i]); s.ElemGroup.Add(ElemGroup[i]);
            s.ElemCat.Add(ElemCat[i]); s.ElemRevitId.Add(ElemRevitId[i]); s.ElemUid.Add(ElemUid[i]);
            s.ElemDoc.Add((byte)docMap[ElemDoc[i]]); s.ElemTag.Add(ElemTag[i]);
            s.ElemSys.Add(ElemSys[i]); s.ElemSysRgb.Add(ElemSysRgb[i]); s.ElemInsul.Add(ElemInsul[i]); s.ElemVer.Add(ElemVer[i]);
            s.ElemCanon.Add(0);
        }
        for (int i = 0; i < n; i++)
        {
            uint nid = map[i + 1];
            if (nid == 0) continue;
            uint c = ElemCanon[i];
            s.ElemCanon[(int)nid - 1] = c > 0 && c <= n && map[c] != 0 ? map[c] : nid;
        }
        foreach (var k in Connected)
        {
            uint a = map[(uint)(k >> 32)], b = map[(uint)k];
            if (a != 0 && b != 0) s.Connected.Add(PairKey(a, b));
        }
        s.CatNames.AddRange(CatNames); s.CatDisc.AddRange(CatDisc);
        CopySystems(s);

        var vmap = new uint[Vertices.Count];
        for (int v = 0; v < Vertices.Count; v++)
        {
            var x = Vertices[v];
            if (x.Id != 0 && (x.Id > n || map[x.Id] == 0)) { vmap[v] = uint.MaxValue; continue; }
            if (x.Id != 0) x.Id = map[x.Id];
            vmap[v] = (uint)s.Vertices.Count;
            s.Vertices.Add(x);
        }
        void Tris(List<uint> src, List<uint> dst)
        {
            for (int t = 0; t + 2 < src.Count; t += 3)
            {
                uint a = vmap[src[t]], b = vmap[src[t + 1]], c = vmap[src[t + 2]];
                if (a == uint.MaxValue || b == uint.MaxValue || c == uint.MaxValue) continue;
                dst.Add(a); dst.Add(b); dst.Add(c);
            }
        }
        Tris(Opaque, s.Opaque);
        Tris(Glass, s.Glass);
        for (int e = 0; e + 1 < Edges.Count; e += 2)
        {
            var a = Edges[e]; var b = Edges[e + 1];
            if (a.Id != 0 && (a.Id > n || map[a.Id] == 0)) continue;
            if (a.Id != 0) { a.Id = map[a.Id]; b.Id = a.Id; }
            s.Edges.Add(a); s.Edges.Add(b);
        }
        foreach (var p0 in Snaps)
        {
            var p = p0;
            if (p.Id != 0 && (p.Id > n || map[p.Id] == 0)) continue;
            if (p.Id != 0) p.Id = map[p.Id];
            s.Snaps.Add(p);
        }
        return s;
    }

    public static ulong PairKey(uint a, uint b) => a < b ? ((ulong)a << 32) | b : ((ulong)b << 32) | a;

    /// <summary>İlk açılan (görünen) kutu; okunan alan (BoxMin/Max) ön yükleme payıyla daha büyük olabilir.</summary>
    public double[]? ViewMin, ViewMax;

    public double[] BoxMin = new double[3], BoxMax = new double[3]; // Revit'ten okunan kutu (yerel)
    public object? Context; // Revit tarafı bağlamı (belge, görünüm, çerçeve) — pencere içeriğine dokunmaz
    public double Seconds, GeoSeconds, TriSeconds, InfoSeconds;   // okuma süresi ve dökümü (Revit geometri, üçgen+kenar, eleman bilgisi)
    // Bu pencerede şimdiye kadarki tüm okumalar (ilk açılış + büyütmeler): süre ve okunan eleman → büyük alan uyarısında
    // gerçek hıza göre süre tahmini (eleman başı süre modele göre çok değişiyor; 2026-10-08 6,5 dk süren okuma).
    public double CumSeconds;
    public int CumRead;
    public string Timing = ""; // okuma süresinin dökümü (teşhis için, bilgi yazısının ipucunda)
    public string RefreshNote = ""; // Yenile (yalnız değişenler) özeti: okunan/çıkarılan eleman, bağlı modeller
    public string Source = "";
    public int ElementCount => Labels.Count;
    public int TriangleCount => (Opaque.Count + Glass.Count) / 3;
}
