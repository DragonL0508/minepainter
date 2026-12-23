using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using MinePainter.Core.Adjustments;
using MinePainter.Core.Effects;
using MinePainter.Core.Compositing;
using MinePainter.Core.Documents;
using MinePainter.Core.History;
using MinePainter.Core.Layers;
using MinePainter.Core.Tiles;
using MinePainter.Core.Vectors;
using SkiaSharp;

namespace MinePainter.Core.IO;

/// <summary>
/// .mpp 專案格式：ZIP 容器 + manifest.json + layers/{guid}.png（按 ContentBounds 裁切）+ thumbnail.png。
/// 向量與調整圖層只存參數（非破壞性的自然結果），開檔重建。
/// </summary>
public static class MppFormat
{
    /// <summary>寫檔預設版本。</summary>
    public const int FormatVersion = 1;

    /// <summary>有圖層帶「原始高清來源」時的版本：舊版程式讀了會拿到空圖層，寧可擋下來。</summary>
    public const int PixelSourceFormatVersion = 2;

    /// <summary>
    /// 有輪廓物件（文字轉為路徑）的檔案。同樣只有真的用到才升：舊版程式不認得這種物件，
    /// 讓它在版本檢查就說「請更新程式」，比讀到一半丟「未知物件類型」清楚。
    /// </summary>
    public const int PathFormatVersion = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    // ---- DTO ----

    public sealed class Manifest
    {
        public int FormatVersion { get; set; } = MppFormat.FormatVersion;
        public int Width { get; set; }
        public int Height { get; set; }

        /// <summary>
        /// 快速模式：專案真正的輸出解析度（畫布是它的代理）。0 或與畫布相同＝一般模式。
        /// 舊版程式讀到會忽略這兩個欄位，檔案照樣打得開 —— 只是會當成一般的 1080p 專案。
        /// </summary>
        public int OutputWidth { get; set; }

        public int OutputHeight { get; set; }

        /// <summary>
        /// 解析度（dpi）。沒有這個欄位的舊檔當 96。舊版程式讀到會忽略（System.Text.Json 預設跳過不認得的欄位），
        /// 檔案照樣打得開，所以加這個欄位不升 FormatVersion。
        /// </summary>
        public float? Dpi { get; set; }

        /// <summary>
        /// 印刷的出血與安全框（公釐）。沒有這個欄位＝不是印刷檔。
        /// 同 <see cref="Dpi"/>：舊版程式讀到會忽略，檔案照樣打得開，所以不升 FormatVersion。
        /// </summary>
        public PrintDto? Print { get; set; }

        public Node Root { get; set; } = new();
    }

    /// <summary>出血與安全框（公釐）。只有兩個數字：裁切線＝畫布內縮出血，安全框＝再內縮安全距離。</summary>
    public sealed class PrintDto
    {
        public double BleedMm { get; set; }
        public double SafeMm { get; set; }
    }

    public sealed class Node
    {
        // group | raster | adjustment（v1 的 "vector" 仍可讀入，會併成 raster）
        public string Type { get; set; } = "group";
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public bool Visible { get; set; } = true;
        public float Opacity { get; set; } = 1f;
        public string Blend { get; set; } = nameof(BlendMode.Normal);
        public int RestrictedChannels { get; set; }

        // group
        public List<Node>? Children { get; set; }
        public bool IsPassThrough { get; set; }
        public string? GroupMaskEntry { get; set; }
        public int[]? GroupMaskBounds { get; set; }
        public byte GroupMaskDefault { get; set; }
        // 保留舊群組遮罩 JSON 欄位名稱；所有圖層皆可使用。
        public float GroupMaskFeather { get; set; }
        public float GroupMaskDensity { get; set; } = 1;
        public bool GroupMaskEnabled { get; set; } = true;
        public bool GroupMaskInverted { get; set; }

        // raster（像素 + 物件同屬一個圖層）
        public int[]? PixelBounds { get; set; } // [l,t,r,b] 圖層座標
        public int[]? Offset { get; set; }
        public string? PixelsEntry { get; set; }
        public List<Element>? Elements { get; set; }

        // 非破壞性縮放的原始高清來源（見 LayerPixelSource）：有這組欄位時 PixelsEntry 不存在，
        // 圖層目前的像素＝SourceEntry 那張 × SourceMatrix，開檔時算回來。
        public string? SourceEntry { get; set; }
        public int[]? SourceBounds { get; set; }      // [l,t,r,b] 文件座標（SourceBaseOffset 基準）
        public int[]? SourceBaseOffset { get; set; }  // [x,y]
        public float[]? SourceMatrix { get; set; }    // 9 值，列優先
        public float[]? SourceTargetRect { get; set; }// [l,t,r,b] 文件座標
        public float? SourceRotation { get; set; }
        public float[]? SourceOriginalSize { get; set; } // [w,h]

        // adjustment
        public string? AdjustmentType { get; set; }
        public Dictionary<string, float>? AdjustmentParams { get; set; }
        /// <summary>參數之外的大塊資料（LUT 表；見 IAdjustment.SaveData）。舊版沒有這欄，null 照讀。</summary>
        public string? AdjustmentData { get; set; }

        // raster 的非破壞性效果堆疊（由先到後）
        public List<EffectDto>? Effects { get; set; }
    }

    public sealed class EffectDto
    {
        public Guid Id { get; set; }
        public string Type { get; set; } = "";
        public Dictionary<string, string>? Params { get; set; }
        public bool Enabled { get; set; } = true;
        public uint Color { get; set; } = 0xFF000000;
        public string? MaskEntry { get; set; }
        public int[]? MaskBounds { get; set; } // [l,t,r,b] doc 座標
        /// <summary>
        /// 遮罩建立當時的圖層位移 [x,y]（<see cref="LayerEffect.MaskAnchor"/>）。舊版程式讀到會忽略
        /// （照它原本的「遮罩釘在畫布上」顯示），檔案照樣打得開，所以不升 FormatVersion。
        /// 舊檔沒有這一欄：以載入當下的圖層位移為錨點 —— 使用者存檔時看到的樣子就此固定下來。
        /// </summary>
        public int[]? MaskAnchor { get; set; }
    }

    public sealed class Outline
    {
        public uint Color { get; set; }
        public float Width { get; set; }
        public uint? GradientStart { get; set; }
        public uint? GradientEnd { get; set; }
        public float? GradientAngle { get; set; }
        public bool? GradientRadial { get; set; }
    }

    public sealed class Element
    {
        public string Type { get; set; } = ""; // text | shape | path
        public Guid Id { get; set; }

        // text
        public string? Text { get; set; }
        public string? FontFamily { get; set; }
        public float? FontSize { get; set; }
        public float[]? Position { get; set; }
        public float? ScaleX { get; set; }
        public float? BaseFontSize { get; set; }
        public float? Rotation { get; set; }
        /// <summary>透視／彎曲變形：3×3 單應矩陣（列主序 9 個值）；WarpPoints = 16 個控制點（x,y 交錯）、WarpFrame = l,t,r,b。</summary>
        public float[]? Deform { get; set; }
        public float[]? WarpPoints { get; set; }
        public float[]? WarpFrame { get; set; }
        public int? Weight { get; set; }
        public bool? Bold { get; set; }
        public bool? Italic { get; set; }
        public bool? Underline { get; set; }
        public bool? Strikethrough { get; set; }
        public string? Align { get; set; } // left | center | right

        // text effects（舊檔沒有這些欄位 → null = 無效果）
        public uint? OutlineColor { get; set; }
        public float? OutlineWidth { get; set; }
        public uint? ShadowColor { get; set; }
        public float? ShadowAngle { get; set; }
        public float? ShadowDistance { get; set; }
        public float? ShadowBlur { get; set; }
        public float? ShadowSpread { get; set; }
        public uint? OutlineGradientStart { get; set; }
        public uint? OutlineGradientEnd { get; set; }
        public float? OutlineGradientAngle { get; set; }
        public bool? OutlineGradientRadial { get; set; }

        /// <summary>多層外框：第 2 層起（由內而外）。第 1 層仍寫在上面的平面欄位，舊版讀得到最內層。</summary>
        public List<Outline>? OutlineLayers { get; set; }
        public uint? GradientStart { get; set; }
        public uint? GradientEnd { get; set; }
        public float? GradientAngle { get; set; }
        public bool? GradientRadial { get; set; }
        public uint? GlowColor { get; set; }
        public float? GlowSize { get; set; }
        public float? GlowSpread { get; set; }
        public float? LetterSpacing { get; set; }
        public float? LineHeight { get; set; }

        // shape
        public string? Kind { get; set; }
        public float[]? Rect { get; set; }
        public uint? FillColor { get; set; }
        public float? StrokeWidth { get; set; }
        public float? CornerRadius { get; set; } // 0 不寫：舊檔沒有這欄＝直角

        /// <summary>path：每條封閉輪廓一個陣列，每個錨點 6 個值（點、進入把手、離開把手的 x,y）。</summary>
        public float[][]? Contours { get; set; }

        public uint? Color { get; set; } // text color / shape stroke color / path fill
    }

    // ---- Save ----

    /// <summary>
    /// 可在背景執行緒呼叫：快照階段在鎖內完成（AddRef 零拷貝），之後只讀不可變資料。
    /// <paramref name="progress"/> 回報 0..1（PNG 編碼是大頭，按圖層數均分）。
    /// </summary>
    public static void Save(Document doc, string path, IProgress<double>? progress = null)
    {
        // 在鎖內建 DTO 樹並抓 raster 快照（AddRef 零拷貝）；離鎖後寫檔
        var rasters = new List<(string Entry, TileSnapshot Snapshot, SKRectI Bounds)>();
        var masks = new List<(string Entry, byte[] Alpha, SKRectI Bounds)>();
        // 原始高清來源：SKImage 本身 immutable，AddRef 不需要，離鎖後直接編碼
        var sources = new List<(string Entry, SKImage Image)>();
        Manifest manifest;
        lock (doc.SyncRoot)
        {
            manifest = new Manifest
            {
                Width = doc.Width,
                Height = doc.Height,
                OutputWidth = doc.IsFastMode ? doc.OutputWidth : 0,
                OutputHeight = doc.IsFastMode ? doc.OutputHeight : 0,
                Dpi = doc.Dpi,
                Print = doc.Print is { } print
                    ? new PrintDto { BleedMm = print.BleedMm, SafeMm = print.SafeMm }
                    : null,
                Root = BuildNode(doc.Root, rasters, masks, sources),
            };
            // 只有真的寫了原始高清來源才升版本，一般檔案照舊是 v1（舊版程式仍讀得到）
            if (sources.Count > 0) manifest.FormatVersion = PixelSourceFormatVersion;
            if (doc.Descendants().Any(n => n is RasterLayer r && r.Elements.Any(e => e is PathElement)))
                manifest.FormatVersion = PathFormatVersion;
        }

        var total = rasters.Count + sources.Count + 2; // 縮圖合成 + 縮圖寫入各算一步
        var done = 0;
        void Step() => progress?.Report(++done / (double)total);

        try
        {
            using var thumbnailSource = Compositor.RenderComposite(doc);
            Step();

            AtomicFile.Write(path, file =>
            {
                using var zip = new ZipArchive(file, ZipArchiveMode.Create);

                using (var manifestStream = zip.CreateEntry("manifest.json").Open())
                {
                    JsonSerializer.Serialize(manifestStream, manifest, JsonOptions);
                }

                // PNG 編碼是存檔的大頭，各層互不相干（快照與 SKImage 都不可變）：一批一批平行編，
                // 編好的照原順序寫進 ZIP —— 檔案內容與逐層編完全一樣。
                var jobs = new List<(string Entry, long Bytes, Func<SKData> Encode)>(rasters.Count + sources.Count);
                foreach (var (entry, snapshot, bounds) in rasters)
                    jobs.Add((entry, (long)bounds.Width * bounds.Height * 4, () => EncodeSnapshotPng(snapshot, bounds)));
                foreach (var (entry, image) in sources)
                    jobs.Add((entry, (long)image.Width * image.Height * 4, () => image.Encode(SKEncodedImageFormat.Png, 100)));

                // 一批幾層：核心數的一半（自動備份會在使用者作畫時跑），且同時攤開的點陣圖不超過約 1 GB
                var largest = jobs.Count == 0 ? 1 : Math.Max(1, jobs.Max(j => j.Bytes));
                var batchSize = (int)Math.Clamp((1L << 30) / largest, 1, Math.Max(1, Environment.ProcessorCount / 2));
                for (var first = 0; first < jobs.Count; first += batchSize)
                {
                    var start = first;
                    var batch = new SKData[Math.Min(batchSize, jobs.Count - start)];
                    try
                    {
                        Parallel.For(0, batch.Length, i => batch[i] = jobs[start + i].Encode());
                    }
                    catch (AggregateException ex) when (ex.InnerException != null)
                    {
                        // 呼叫端（存檔失敗的訊息）看到的仍是原本的例外
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    }
                    for (var i = 0; i < batch.Length; i++)
                    {
                        // PNG 已經壓縮過，ZIP 再 deflate 一次只是浪費 CPU —— 直接存
                        using (var data = batch[i])
                        using (var stream = zip.CreateEntry(jobs[start + i].Entry, CompressionLevel.NoCompression).Open())
                        {
                            data.SaveTo(stream);
                        }
                        Step();
                    }
                }

                foreach (var (entry, alpha, bounds) in masks)
                {
                    using var stream = zip.CreateEntry(entry, CompressionLevel.NoCompression).Open();
                    EncodeMaskPng(alpha, bounds, stream);
                }

                WriteThumbnail(zip, thumbnailSource);
                Step();
            });
        }
        finally
        {
            foreach (var (_, snapshot, _) in rasters) snapshot.Dispose();
        }
    }

    private static Node BuildNode(LayerNode layer, List<(string, TileSnapshot, SKRectI)> rasters,
        List<(string, byte[], SKRectI)> masks, List<(string Entry, SKImage Image)> sources)
    {
        var node = new Node
        {
            Id = layer.Id,
            Name = layer.Name,
            Visible = layer.IsVisible,
            Opacity = layer.Opacity,
            Blend = layer.BlendMode.ToString(),
            RestrictedChannels = layer.RestrictedChannels,
        };

        if (layer.Mask is { } mask)
        {
            var maskBounds = mask.Bounds;
            node.GroupMaskBounds = [maskBounds.Left, maskBounds.Top, maskBounds.Right, maskBounds.Bottom];
            node.GroupMaskDefault = mask.DefaultValue;
            node.GroupMaskFeather = mask.Feather;
            node.GroupMaskDensity = mask.Density;
            node.GroupMaskEnabled = mask.Enabled;
            node.GroupMaskInverted = mask.Inverted;
            if (!maskBounds.IsEmpty)
            {
                node.GroupMaskEntry = $"layers/{layer.Id:N}.mask.png";
                masks.Add((node.GroupMaskEntry, mask.Alpha, maskBounds));
            }
        }

        switch (layer)
        {
            case GroupLayer group:
                node.Type = "group";
                node.IsPassThrough = group.IsPassThrough;
                node.Children = group.Children.Select(c => BuildNode(c, rasters, masks, sources)).ToList();
                break;

            case RasterLayer raster:
                node.Type = "raster";
                node.Offset = [raster.Offset.X, raster.Offset.Y];
                // 有原始高清那份就只存它（＋變形參數），縮放後的像素開檔時算回來 ——
                // 這樣專案檔永遠記得這層本來多清楚，縮小存檔後再拉大也不糊。
                if (raster.ValidPixelSource is { } src)
                {
                    var srcEntry = $"layers/{raster.Id:N}.src.png";
                    node.SourceEntry = srcEntry;
                    node.SourceBounds = [src.Bounds.Left, src.Bounds.Top, src.Bounds.Right, src.Bounds.Bottom];
                    node.SourceBaseOffset = [src.BaseOffset.X, src.BaseOffset.Y];
                    var m = src.Matrix;
                    node.SourceMatrix =
                    [
                        m.ScaleX, m.SkewX, m.TransX,
                        m.SkewY, m.ScaleY, m.TransY,
                        m.Persp0, m.Persp1, m.Persp2,
                    ];
                    node.SourceTargetRect =
                        [src.TargetRect.Left, src.TargetRect.Top, src.TargetRect.Right, src.TargetRect.Bottom];
                    node.SourceRotation = src.RotationDeg;
                    node.SourceOriginalSize = [src.OriginalSize.Width, src.OriginalSize.Height];
                    sources.Add((srcEntry, src.Pixels));
                    if (raster.HasElements)
                        node.Elements = raster.Elements.Select(BuildElement).ToList();
                    break;
                }
                var bounds = raster.Surface.ContentBounds;
                if (!bounds.IsEmpty)
                {
                    var entry = $"layers/{raster.Id:N}.png";
                    node.PixelBounds = [bounds.Left, bounds.Top, bounds.Right, bounds.Bottom];
                    node.PixelsEntry = entry;
                    rasters.Add((entry, raster.Surface.Snapshot(), bounds));
                }
                if (raster.HasElements)
                    node.Elements = raster.Elements.Select(BuildElement).ToList();
                break;

            case AdjustmentLayer adj:
                node.Type = "adjustment";
                node.AdjustmentType = adj.Adjustment.TypeId;
                node.AdjustmentParams = adj.Adjustment.SaveParams();
                node.AdjustmentData = adj.Adjustment.SaveData();
                break;

            default:
                throw new NotSupportedException($"未知圖層類型：{layer.GetType().Name}");
        }

        // 效果堆疊掛在 LayerNode：一般圖層與群組（整組一起吃）都寫得出來
        if (layer.HasEffects) node.Effects = BuildEffectDtos(layer, masks);
        return node;
    }

    private static List<EffectDto> BuildEffectDtos(
        LayerNode layer, List<(string Entry, byte[] Alpha, SKRectI Bounds)> masks)
    {
        var list = new List<EffectDto>();
        foreach (var fx in layer.Effects)
        {
            var dto = new EffectDto
            {
                Id = fx.Id,
                Type = EffectSerializer.TypeIdOf(fx.Effect),
                Params = EffectSerializer.Save(fx.Effect),
                Enabled = fx.Enabled,
                Color = (uint)fx.Color,
            };
            if (fx.Mask is { } mask && !mask.Bounds.IsEmpty)
            {
                var mb = mask.Bounds;
                var entry = $"masks/{fx.Id:N}.png";
                masks.Add((entry, ReadMaskAlpha(mask, mb), mb));
                dto.MaskEntry = entry;
                dto.MaskBounds = [mb.Left, mb.Top, mb.Right, mb.Bottom];
                var anchor = fx.MaskAnchor ?? layer.EffectOffset;
                dto.MaskAnchor = [anchor.X, anchor.Y];
            }
            list.Add(dto);
        }
        return list;
    }

    private static Element BuildElement(VectorElement el) => el switch
    {
        TextElement t => new Element
        {
            Type = "text",
            Id = t.Id,
            Text = t.Text,
            FontFamily = t.FontFamily,
            FontSize = t.FontSize,
            Color = (uint)t.Color,
            Position = [t.Position.X, t.Position.Y],
            ScaleX = t.ScaleX,
            BaseFontSize = t.BaseFontSize,
            Rotation = t.Rotation,
            Deform = t.Deform is { } d ? MatrixToArray(d.Projective) : null,
            WarpPoints = t.Deform?.Warp is { } w ? w.Points.SelectMany(p => new[] { p.X, p.Y }).ToArray() : null,
            WarpFrame = t.Deform?.Warp is { } wf ? [wf.Frame.Left, wf.Frame.Top, wf.Frame.Right, wf.Frame.Bottom] : null,
            Weight = t.FontWeight,
            Bold = t.Bold,
            Italic = t.Italic,
            Underline = t.Underline,
            Strikethrough = t.Strikethrough,
            Align = t.Alignment switch
            {
                TextAlign.Center => "center",
                TextAlign.Right => "right",
                _ => "left",
            },
            OutlineColor = t.Stroke is { } ts ? (uint)ts.Color : null,
            OutlineWidth = t.Stroke?.Width,
            ShadowColor = t.Shadow is { } sh ? (uint)sh.Color : null,
            ShadowAngle = t.Shadow?.Angle,
            ShadowDistance = t.Shadow?.Distance,
            ShadowBlur = t.Shadow?.Blur,
            ShadowSpread = t.Shadow?.Spread,
            OutlineGradientStart = t.Stroke?.Gradient is { } sg ? (uint)sg.Start : null,
            OutlineGradientEnd = t.Stroke?.Gradient is { } sg2 ? (uint)sg2.End : null,
            OutlineGradientAngle = t.Stroke?.Gradient?.Angle,
            OutlineGradientRadial = t.Stroke?.Gradient?.Radial,
            OutlineLayers = t.Stroke?.Outer is { } outer
                ? outer.Layers().Select(o => new Outline
                {
                    Color = (uint)o.Color,
                    Width = o.Width,
                    GradientStart = o.Gradient is { } og ? (uint)og.Start : null,
                    GradientEnd = o.Gradient is { } og2 ? (uint)og2.End : null,
                    GradientAngle = o.Gradient?.Angle,
                    GradientRadial = o.Gradient?.Radial,
                }).ToList()
                : null,
            GradientStart = t.Gradient is { } g ? (uint)g.Start : null,
            GradientEnd = t.Gradient is { } g2 ? (uint)g2.End : null,
            GradientAngle = t.Gradient?.Angle,
            GradientRadial = t.Gradient?.Radial,
            GlowColor = t.Glow is { } gl ? (uint)gl.Color : null,
            GlowSize = t.Glow?.Size,
            GlowSpread = t.Glow?.Spread,
            LetterSpacing = t.LetterSpacing,
            LineHeight = t.LineHeightScale,
        },
        ShapeElement s => new Element
        {
            Type = "shape",
            Id = s.Id,
            Kind = s.Kind.ToString(),
            Rect = [s.Rect.Left, s.Rect.Top, s.Rect.Right, s.Rect.Bottom],
            FillColor = s.FillColor is { } f ? (uint)f : null,
            Color = (uint)s.StrokeColor,
            StrokeWidth = s.StrokeWidth,
            CornerRadius = s.CornerRadius > 0 ? s.CornerRadius : null,
        },
        PathElement path => new Element
        {
            Type = "path",
            Id = path.Id,
            Color = (uint)path.Color,
            Contours =
            [
                .. path.Contours.Select(c => c.Anchors.SelectMany(a => new[]
                {
                    a.Point.X, a.Point.Y, a.HandleIn.X, a.HandleIn.Y, a.HandleOut.X, a.HandleOut.Y,
                }).ToArray()),
            ],
        },
        _ => throw new NotSupportedException($"未知向量元素：{el.GetType().Name}"),
    };

    private static SKData EncodeSnapshotPng(TileSnapshot snapshot, SKRectI bounds)
    {
        var info = new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            foreach (var (idx, tile) in snapshot.Tiles)
            {
                var tileRect = idx.ToPixelRect();
                if (!tileRect.IntersectsWith(bounds)) continue;
                using var pixmap = tile.AsPixmap();
                using var img = SKImage.FromPixels(pixmap);
                canvas.DrawImage(img, tileRect.Left - bounds.Left, tileRect.Top - bounds.Top);
            }
        }
        return bitmap.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("PNG 編碼失敗。");
    }

    private static void WriteThumbnail(ZipArchive zip, SKImage composite)
    {
        const int maxSide = 256;
        var scale = Math.Min(1f, maxSide / (float)Math.Max(composite.Width, composite.Height));
        var w = Math.Max(1, (int)(composite.Width * scale));
        var h = Math.Max(1, (int)(composite.Height * scale));

        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.White);
        using (var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium })
        {
            surface.Canvas.DrawImage(composite, SKRect.Create(w, h), paint);
        }
        using var img = surface.Snapshot();
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 90);
        using var stream = zip.CreateEntry("thumbnail.png", CompressionLevel.NoCompression).Open();
        encoded.SaveTo(stream);
    }

    // ---- Load ----

    public static Document Load(string path)
    {
        using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);

        var manifestEntry = zip.GetEntry("manifest.json")
            ?? throw new InvalidDataException("缺少 manifest.json，不是有效的 .mpp 檔。");
        Manifest manifest;
        using (var stream = manifestEntry.Open())
        {
            manifest = JsonSerializer.Deserialize<Manifest>(stream, JsonOptions)
                ?? throw new InvalidDataException("manifest.json 解析失敗。");
        }
        if (manifest.FormatVersion > PathFormatVersion)
            throw new InvalidDataException($"檔案版本 {manifest.FormatVersion} 過新，請更新程式。");

        var doc = new Document(manifest.Width, manifest.Height);
        doc.SetOutputSize(manifest.OutputWidth, manifest.OutputHeight);
        if (manifest.Dpi is { } dpi) doc.Dpi = dpi;
        if (manifest.Print is { } print) doc.Print = new Documents.PrintSpec(print.BleedMm, print.SafeMm);
        lock (doc.SyncRoot)
        {
            foreach (var childNode in manifest.Root.Children ?? [])
            {
                var built = BuildLayer(childNode, zip);
                doc.Root.Add(built);
                if (built is RasterLayer raster) MigrateTextLayers(doc.Root, raster);
            }

            doc.ActiveLayer = doc.Root.Children.LastOrDefault();
        }
        return doc;
    }

    private static LayerNode BuildLayer(Node node, ZipArchive zip)
    {
        LayerNode layer = node.Type switch
        {
            "group" => BuildGroup(node, zip),
            // "vector" 是 v1 的獨立向量圖層，現已併入一般圖層
            "raster" or "vector" => BuildRaster(node, zip),
            "adjustment" => BuildAdjustment(node),
            _ => throw new InvalidDataException($"未知圖層類型：{node.Type}"),
        };

        layer.Id = node.Id;
        layer.Name = node.Name;
        layer.IsVisible = node.Visible;
        layer.Opacity = node.Opacity;
        layer.RestrictedChannels = node.RestrictedChannels & 7;
        layer.BlendMode = Enum.TryParse<BlendMode>(node.Blend, out var blend) ? blend : BlendMode.Normal;
        layer.Mask = LoadLayerMask(node, zip);
        // 效果堆疊掛在 LayerNode：一般圖層與群組同一條路徑
        if (layer.CanHaveEffects && LoadEffects(node, zip, layer.EffectOffset) is { Count: > 0 } fx) layer.SetEffects(fx);
        return layer;
    }

    private static LayerMask? LoadLayerMask(Node node, ZipArchive zip)
    {
        if (node.GroupMaskBounds is [var left, var top, var right, var bottom])
        {
            var bounds = new SKRectI(left, top, right, bottom);
            if (bounds.Width < 0 || bounds.Height < 0) throw new InvalidDataException("Invalid layer mask dimensions.");
            var alpha = bounds.IsEmpty ? [] : new byte[checked(bounds.Width * bounds.Height)];
            if (!bounds.IsEmpty)
            {
                var entry = node.GroupMaskEntry == null ? null : zip.GetEntry(node.GroupMaskEntry);
                if (entry == null) throw new InvalidDataException("Missing layer mask.");
                using var stream = entry.Open();
                using var bitmap = SKBitmap.Decode(stream);
                if (bitmap == null || bitmap.Width != bounds.Width || bitmap.Height != bounds.Height)
                    throw new InvalidDataException("Invalid layer mask dimensions.");
                for (var y = 0; y < bounds.Height; y++)
                    ReadAlphaRow(bitmap, y, alpha.AsSpan(y * bounds.Width, bounds.Width));
            }
            return new LayerMask(bounds, alpha, node.GroupMaskDefault)
            {
                Feather = node.GroupMaskFeather,
                Density = node.GroupMaskDensity,
                Enabled = node.GroupMaskEnabled,
                Inverted = node.GroupMaskInverted,
            };
        }
        return null;
    }

    private static GroupLayer BuildGroup(Node node, ZipArchive zip)
    {
        var group = new GroupLayer { IsPassThrough = node.IsPassThrough };
        foreach (var child in node.Children ?? [])
        {
            var layer = BuildLayer(child, zip);
            group.Add(layer);
            if (layer is RasterLayer raster) MigrateTextLayers(group, raster);
        }
        return group;
    }

    /// <summary>
    /// 舊檔相容：文字一定自己一層 —— 像素＋文字同層、或一層多段文字的，把文字拆成各自的圖層；
    /// 文字自帶的外框／陰影／光暈／漸層改成該圖層的效果堆疊（元素本身的效果欄位清掉）。
    /// </summary>
    private static void MigrateTextLayers(GroupLayer group, RasterLayer raster)
    {
        var texts = raster.Elements.OfType<TextElement>().ToList();
        if (texts.Count == 0) return;

        var needSplit = raster.Surface.TileCount > 0 || raster.Elements.Count > 1;
        if (!needSplit)
        {
            MigrateTextEffects(raster, texts[0]);
            if (raster.Name.Length == 0) raster.Name = VectorCommands.TextLayerNameFor(texts[0].Text);
            return;
        }

        var index = group.IndexOf(raster);
        foreach (var text in texts)
        {
            raster.RemoveElement(text.Id);
            var layer = new RasterLayer { Name = VectorCommands.TextLayerNameFor(text.Text), Opacity = raster.Opacity, IsVisible = raster.IsVisible };
            layer.AddElement(text);
            MigrateTextEffects(layer, text);
            group.Insert(++index, layer);
        }
    }

    private static void MigrateTextEffects(RasterLayer layer, TextElement text)
    {
        if (text.Stroke == null && text.Shadow == null && text.Glow == null && text.Gradient == null) return;
        var effects = new List<LayerEffect>(layer.Effects);

        if (text.Gradient is { } g)
        {
            effects.Add(LayerEffect.Create(new ObjectGradientEffect
            {
                Stops = GradientStops.Two(g.Start, g.End), Angle = g.Angle, Radial = g.Radial,
            }));
        }
        if (text.Stroke is { } stroke)
        {
            // 由內而外：每層外框以「目前已擴大的形狀」再往外描，等同舊的巢狀外框
            foreach (var s in stroke.Layers())
            {
                if (s.Width <= 0.01f) continue;
                effects.Add(LayerEffect.Create(new ObjectOutlineEffect
                {
                    Width = Math.Max(1, (int)MathF.Round(s.Width)), Color = s.Color,
                }));
            }
        }
        if (text.Shadow is { } sh)
        {
            var rad = sh.Angle * MathF.PI / 180f;
            effects.Add(LayerEffect.Create(new ObjectShadowEffect
            {
                OffsetX = (int)MathF.Round(MathF.Cos(rad) * sh.Distance),
                OffsetY = (int)MathF.Round(MathF.Sin(rad) * sh.Distance),
                Blur = Math.Clamp((int)MathF.Round(sh.Blur), 0, 50),
                Opacity = (int)MathF.Round(sh.Color.Alpha / 2.55f),
                Color = sh.Color.WithAlpha(255),
            }));
        }
        if (text.Glow is { } glow)
        {
            effects.Add(LayerEffect.Create(new ObjectGlowEffect
            {
                Size = Math.Clamp((int)MathF.Round(glow.Size), 1, 100),
                Spread = Math.Clamp((int)MathF.Round(glow.Spread), 0, 30),
                Opacity = (int)MathF.Round(glow.Color.Alpha / 2.55f),
                Color = glow.Color.WithAlpha(255),
            }));
        }

        layer.ReplaceElement(text with { Stroke = null, Shadow = null, Glow = null, Gradient = null });
        layer.SetEffects(effects);
    }

    private static RasterLayer BuildRaster(Node node, ZipArchive zip)
    {
        var layer = new RasterLayer();
        if (node.Offset is [var ox, var oy]) layer.Offset = new SKPointI(ox, oy);

        if (node.PixelsEntry != null && node.PixelBounds is [var l, var t, _, _])
        {
            var entry = zip.GetEntry(node.PixelsEntry)
                ?? throw new InvalidDataException($"缺少像素資料：{node.PixelsEntry}");
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;

            using var decoded = SKBitmap.Decode(ms)
                ?? throw new InvalidDataException($"像素資料解碼失敗：{node.PixelsEntry}");
            using var converted = ConvertIfNotBgraPremul(decoded);
            using var pixmap = (converted ?? decoded).PeekPixels();
            layer.Surface.CopyFrom(pixmap, new SKPointI(l, t));
        }
        else if (BuildPixelSource(node, zip) is { } source)
        {
            // 存的是原始高清那份：把縮放後的樣子算回來，原始留在圖層上給下一次變形用
            source.RenderInto(layer);
            source.Revision = layer.Surface.Revision;
            layer.SetPixelSource(source);
        }

        foreach (var el in node.Elements ?? [])
            layer.AddElement(BuildElement(el));

        return layer;
    }

    /// <summary>
    /// 讀回非破壞性縮放的原始高清來源；欄位不齊（舊檔、或這層本來就沒有）回 null。
    /// 讀不到影像不擋開檔 —— 大不了這層是空的，總比整份檔案打不開好。
    /// </summary>
    private static LayerPixelSource? BuildPixelSource(Node node, ZipArchive zip)
    {
        if (node.SourceEntry is not { } name) return null;
        if (node.SourceBounds is not [var sl, var st, var sr, var sb]) return null;
        if (node.SourceBaseOffset is not [var bx, var by]) return null;
        if (node.SourceMatrix is not [var a, var b, var c, var d, var e, var f, var g, var h, var i]) return null;
        if (node.SourceTargetRect is not [var tl, var tt, var tr, var tb]) return null;
        if (node.SourceOriginalSize is not [var ow, var oh]) return null;

        var entry = zip.GetEntry(name);
        if (entry == null) return null;
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        ms.Position = 0;
        using var decoded = SKBitmap.Decode(ms);
        if (decoded == null) return null;
        using var converted = ConvertIfNotBgraPremul(decoded);
        var image = SKImage.FromBitmap(converted ?? decoded);
        if (image == null) return null;

        var matrix = new SKMatrix(a, b, c, d, e, f, g, h, i);
        return new LayerPixelSource(image, new SKRectI(sl, st, sr, sb), matrix, new SKPointI(bx, by),
            new SKRect(tl, tt, tr, tb), node.SourceRotation ?? 0f, new SKSize(ow, oh), revision: 0);
    }

    /// <summary>檔案裡的效果堆疊（一般圖層與群組共用）。未知效果略過，不擋開檔。</summary>
    private static List<LayerEffect> LoadEffects(Node node, ZipArchive zip, SKPointI legacyAnchor)
    {
        var list = new List<LayerEffect>();
        if (node.Effects is { Count: > 0 } effects)
        {
            foreach (var dto in effects)
            {
                IEffect effect;
                try
                {
                    effect = EffectSerializer.Load(dto.Type, dto.Params);
                }
                catch (Exception)
                {
                    continue; // 未知效果（新版檔案）：略過，不擋開檔
                }
                MaskSurface? mask = null;
                if (dto.MaskEntry != null && dto.MaskBounds is [var ml, var mt, var mr, var mb] &&
                    zip.GetEntry(dto.MaskEntry) is { } maskEntry)
                {
                    using var stream = maskEntry.Open();
                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    ms.Position = 0;
                    using var decoded = SKBitmap.Decode(ms);
                    if (decoded != null) mask = DecodeMask(decoded, new SKRectI(ml, mt, mr, mb));
                }
                list.Add(new LayerEffect(dto.Id == Guid.Empty ? Guid.NewGuid() : dto.Id, effect, dto.Enabled, mask)
                {
                    Color = new SKColor(dto.Color),
                    MaskAnchor = mask == null ? null
                        : dto.MaskAnchor is [var ax, var ay] ? new SKPointI(ax, ay) : legacyAnchor,
                });
            }
        }
        return list;
    }

    // ---- 效果遮罩 PNG（BGRA，值放 alpha） ----

    private static byte[] ReadMaskAlpha(MaskSurface mask, SKRectI bounds)
    {
        var alpha = new byte[bounds.Width * bounds.Height];
        foreach (var (idx, tile) in mask.Tiles)
        {
            var tileRect = idx.ToPixelRect();
            var inter = SKRectI.Intersect(tileRect, bounds);
            if (inter.Width <= 0 || inter.Height <= 0) continue;
            for (var y = inter.Top; y < inter.Bottom; y++)
            {
                Array.Copy(tile.Alpha, (y - tileRect.Top) * MaskTile.Size + (inter.Left - tileRect.Left),
                    alpha, (y - bounds.Top) * bounds.Width + (inter.Left - bounds.Left), inter.Width);
            }
        }
        return alpha;
    }

    private static void EncodeMaskPng(byte[] alpha, SKRectI bounds, Stream stream)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        var span = bitmap.GetPixelSpan();
        unsafe
        {
            fixed (byte* p = span)
            {
                var px = (uint*)p;
                for (var i = 0; i < alpha.Length; i++) px[i] = (uint)alpha[i] << 24 | 0x00FFFFFF;
            }
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        data.SaveTo(stream);
    }

    private static MaskSurface DecodeMask(SKBitmap decoded, SKRectI bounds)
    {
        var mask = new MaskSurface();
        var w = Math.Min(decoded.Width, bounds.Width);
        var h = Math.Min(decoded.Height, bounds.Height);
        var row = new byte[Math.Max(0, w)];
        for (var y = 0; y < h; y++)
        {
            var docY = bounds.Top + y;
            ReadAlphaRow(decoded, y, row);
            for (var x = 0; x < w; x++)
            {
                var a = row[x];
                if (a == 0) continue;
                var docX = bounds.Left + x;
                var idx = TileIndex.FromPixel(docX, docY);
                var tileRect = idx.ToPixelRect();
                mask.GetForWrite(idx).Alpha[(docY - tileRect.Top) * MaskTile.Size + (docX - tileRect.Left)] = a;
            }
        }
        mask.ExtendBounds(bounds);
        return mask;
    }

    /// <summary>解碼後點陣圖第 y 列的 alpha。8888 直接抄第 4 個位元組；其他色彩型別（灰階 PNG…）才逐像素問 Skia。</summary>
    private static void ReadAlphaRow(SKBitmap bitmap, int y, Span<byte> into)
    {
        if (bitmap.ColorType is SKColorType.Bgra8888 or SKColorType.Rgba8888)
        {
            var row = bitmap.GetPixelSpan().Slice(y * bitmap.RowBytes, into.Length * 4);
            for (var x = 0; x < into.Length; x++) into[x] = row[x * 4 + 3];
        }
        else
        {
            for (var x = 0; x < into.Length; x++) into[x] = bitmap.GetPixel(x, y).Alpha;
        }
    }

    private static float[] MatrixToArray(SKMatrix m) =>
        [m.ScaleX, m.SkewX, m.TransX, m.SkewY, m.ScaleY, m.TransY, m.Persp0, m.Persp1, m.Persp2];

    private static TextDeform? ReadDeform(Element el)
    {
        if (el.Deform is not { Length: 9 } d) return null;
        var m = new SKMatrix(d[0], d[1], d[2], d[3], d[4], d[5], d[6], d[7], d[8]);
        Tools.WarpMesh? warp = null;
        if (el.WarpPoints is { Length: 32 } wp && el.WarpFrame is { Length: 4 } wf)
        {
            var pts = new SKPoint[16];
            for (var i = 0; i < 16; i++) pts[i] = new SKPoint(wp[i * 2], wp[i * 2 + 1]);
            warp = new Tools.WarpMesh(pts, new SKRect(wf[0], wf[1], wf[2], wf[3]));
        }
        var deform = new TextDeform(m, warp);
        return deform.IsIdentity ? null : deform;
    }

    private static VectorElement BuildElement(Element el) => el.Type switch
    {
        "text" => new TextElement
        {
            Id = el.Id,
            Text = el.Text ?? "",
            FontFamily = el.FontFamily ?? "Microsoft JhengHei",
            FontSize = el.FontSize ?? 48f,
            Color = new SKColor(el.Color ?? 0xFF000000),
            Position = el.Position is [var x, var y] ? new SKPoint(x, y) : default,
            ScaleX = el.ScaleX ?? 1f,
            BaseFontSize = el.BaseFontSize,
            Rotation = el.Rotation ?? 0f,
            Deform = ReadDeform(el),
            FontWeight = el.Weight ?? 400,
            Bold = el.Bold ?? false,
            Italic = el.Italic ?? false,
            Underline = el.Underline ?? false,
            Strikethrough = el.Strikethrough ?? false,
            Alignment = el.Align switch
            {
                "center" => TextAlign.Center,
                "right" => TextAlign.Right,
                _ => TextAlign.Left,
            },
            Stroke = el.OutlineColor is { } oc
                ? new TextStroke
                {
                    Color = new SKColor(oc),
                    Width = el.OutlineWidth ?? 3f,
                    Gradient = ReadGradient(el.OutlineGradientStart, el.OutlineGradientEnd,
                        el.OutlineGradientAngle, el.OutlineGradientRadial),
                    Outer = ReadOutlineLayers(el.OutlineLayers),
                }
                : null,
            Shadow = el.ShadowColor is { } sc
                ? new TextShadow
                {
                    Color = new SKColor(sc),
                    Angle = el.ShadowAngle ?? 45f,
                    Distance = el.ShadowDistance ?? 6f,
                    Blur = el.ShadowBlur ?? 6f,
                    Spread = el.ShadowSpread ?? 0f,
                }
                : null,
            Gradient = ReadGradient(el.GradientStart, el.GradientEnd,
                el.GradientAngle, el.GradientRadial),
            Glow = el.GlowColor is { } gc
                ? new TextGlow
                {
                    Color = new SKColor(gc),
                    Size = el.GlowSize ?? 12f,
                    Spread = el.GlowSpread ?? 0f,
                }
                : null,
            LetterSpacing = el.LetterSpacing ?? 0f,
            LineHeightScale = el.LineHeight ?? TextElement.DefaultLineHeightScale,
        },
        "shape" => new ShapeElement
        {
            Id = el.Id,
            Kind = Enum.TryParse<ShapeKind>(el.Kind, out var k) ? k : ShapeKind.Rectangle,
            Rect = el.Rect is [var rl, var rt, var rr, var rb] ? new SKRect(rl, rt, rr, rb) : default,
            FillColor = el.FillColor is { } f ? new SKColor(f) : null,
            StrokeColor = new SKColor(el.Color ?? 0xFF000000),
            StrokeWidth = el.StrokeWidth ?? 0f,
            CornerRadius = el.CornerRadius ?? 0f,
        },
        "path" => new PathElement
        {
            Id = el.Id,
            Color = new SKColor(el.Color ?? 0xFF000000),
            Contours =
            [
                .. (el.Contours ?? []).Select(values => new PenPath(
                    [
                        .. values.Chunk(6).Where(a => a.Length == 6).Select(a => new PenAnchor(
                            new SKPoint(a[0], a[1]), new SKPoint(a[2], a[3]), new SKPoint(a[4], a[5]))),
                    ],
                    Closed: true, Finished: true)),
            ],
        },
        _ => throw new InvalidDataException($"未知物件類型：{el.Type}"),
    };

    /// <summary>漸層欄位缺一（舊檔／手改）就當作沒有漸層。</summary>
    /// <summary>第 2 層起的外框（由內而外）；超過上限的層數捨棄。</summary>
    private static TextStroke? ReadOutlineLayers(List<Outline>? layers)
    {
        if (layers is not { Count: > 0 }) return null;
        var list = layers.Take(TextStroke.MaxLayers - 1).Select(o => new TextStroke
        {
            Color = new SKColor(o.Color),
            Width = Math.Clamp(o.Width, 0f, 500f),
            Gradient = ReadGradient(o.GradientStart, o.GradientEnd, o.GradientAngle, o.GradientRadial),
        }).ToList();
        return TextStroke.FromLayers(list);
    }

    private static TextGradient? ReadGradient(uint? start, uint? end, float? angle, bool? radial) =>
        start is { } s && end is { } e
            ? new TextGradient
            {
                Start = new SKColor(s),
                End = new SKColor(e),
                Angle = angle ?? 90f,
                Radial = radial ?? false,
            }
            : null;

    /// <summary>不是 BGRA premul 才轉一份新的（呼叫端 Dispose）；已經是就回 null、直接用原本那張，不多複製整層。</summary>
    private static SKBitmap? ConvertIfNotBgraPremul(SKBitmap source)
    {
        if (source.ColorType == SKColorType.Bgra8888 && source.AlphaType == SKAlphaType.Premul)
            return null;

        var info = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var converted = new SKBitmap(info);
        using var canvas = new SKCanvas(converted);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(source, 0, 0);
        return converted;
    }

    private static AdjustmentLayer BuildAdjustment(Node node)
    {
        var adjustment = AdjustmentRegistry.Load(
            node.AdjustmentType ?? throw new InvalidDataException("調整圖層缺少類型"), node.AdjustmentParams, node.AdjustmentData);
        return new AdjustmentLayer(adjustment);
    }

    // ---- 匯出 ----

    /// <summary>
    /// 匯出合成影像。JPEG 會先鋪白底去 alpha。
    /// <paramref name="width"/>/<paramref name="height"/> 指定時會等比（或依呼叫端給的比例）縮放。
    /// 可在背景執行緒呼叫（合成內部自行取鎖）。
    /// </summary>
    public static void Export(Document doc, string path, int jpegQuality = 92,
        int? width = null, int? height = null, IProgress<double>? progress = null)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var isJpeg = ext is ".jpg" or ".jpeg";
        // 預設輸出尺寸＝專案的輸出解析度：快速模式下畫布只是 1080p 的代理（見 OutputRender）
        var outW = Math.Max(1, width ?? doc.OutputWidth);
        var outH = Math.Max(1, height ?? doc.OutputHeight);
        using var composite = Documents.OutputRender.Render(doc,
            progress == null ? null : new Progress<double>(v => progress.Report(v * 0.4)));
        progress?.Report(0.4);

        SKData encoded;
        if (isJpeg || outW != composite.Width || outH != composite.Height)
        {
            var info = new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            surface.Canvas.Clear(isJpeg ? SKColors.White : SKColors.Transparent);
            using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High })
            {
                surface.Canvas.DrawImage(composite, SKRect.Create(outW, outH), paint);
            }
            using var flattened = surface.Snapshot();
            if (isJpeg)
            {
                // 色度不次取樣（4:4:4）：預設的 4:2:0 把色度縮成四分之一，紅字、細色線的邊緣會糊成粉紅／暗紅，
                // 縮圖上最常見的「顏色不準」就是它。檔案大一些，但縮圖本來就沒幾百 KB。
                using var pixmap = flattened.PeekPixels()
                    ?? throw new InvalidOperationException("影像編碼失敗");
                encoded = pixmap.Encode(new SKJpegEncoderOptions(Math.Clamp(jpegQuality, 1, 100),
                    SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore))
                    ?? throw new InvalidOperationException("影像編碼失敗");
            }
            else
            {
                encoded = flattened.Encode(SKEncodedImageFormat.Png, 100)
                    ?? throw new InvalidOperationException("影像編碼失敗");
            }
        }
        else
        {
            encoded = composite.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new InvalidOperationException("影像編碼失敗");
        }
        progress?.Report(0.9);

        using (encoded) AtomicFile.Write(path, encoded.SaveTo);
        progress?.Report(1);
    }
}
