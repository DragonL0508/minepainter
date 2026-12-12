using System.Runtime.InteropServices;
using SkiaSharp;

namespace MinePainter.Core.IO;

/// <summary>
/// Skia 不認得的影像交給 Windows 自己的解碼器（WIC，Windows Imaging Component）：
/// TIFF、JPEG XR、DDS、ICO／CUR 內建；HEIC／HEIF、AVIF、JPEG XL、相機 RAW 要使用者
/// 從 Microsoft Store 裝了對應的延伸模組才有 —— 檔案總管看得到縮圖的，這裡就開得起來。
///
/// 直接照 vtable 位置呼叫 COM，不宣告介面：只用到五個方法，索引對照 wincodec.h。
/// shortcut: 不套內嵌 ICC、不看 EXIF 方向（HEIF 解碼器自己會轉正），要的話加 IWICColorTransform。
/// </summary>
internal static unsafe partial class WicCodec
{
    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, nint* instance);

    [LibraryImport("shlwapi.dll")]
    private static partial nint SHCreateMemStream(byte* data, uint length);

    private static void** Vtable(nint com) => *(void***)com;

    private static void Release(nint com)
    {
        if (com != 0) ((delegate* unmanaged<nint, uint>)Vtable(com)[2])(com);
    }

    /// <summary>解成 premul BGRA；Windows 也不認得（或不是 Windows）回傳 null。</summary>
    public static SKBitmap? TryDecode(byte[] data)
    {
        if (!OperatingSystem.IsWindows() || data.Length == 0) return null;

        // 介面執行緒已經是 STA：回傳 RPC_E_CHANGED_MODE（負值），COM 照樣能用，只是不歸我們收
        var initialized = CoInitializeEx(0, 0) >= 0;
        nint factory = 0, stream = 0, decoder = 0, frame = 0, converter = 0;
        SKBitmap? bitmap = null;
        try
        {
            var clsidFactory = new Guid("cacaf262-9370-4615-a13b-9f5539da4c0a");
            var iidFactory = new Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
            if (CoCreateInstance(&clsidFactory, 0, 1, &iidFactory, &factory) < 0) return null;

            fixed (byte* p = data) stream = SHCreateMemStream(p, (uint)data.Length); // 會複製一份
            if (stream == 0) return null;

            // IWICImagingFactory::CreateDecoderFromStream
            if (((delegate* unmanaged<nint, nint, Guid*, uint, nint*, int>)Vtable(factory)[4])(
                    factory, stream, null, 0, &decoder) < 0) return null;
            // IWICBitmapDecoder::GetFrame(0)：多頁 TIFF、動畫只取第一張
            if (((delegate* unmanaged<nint, uint, nint*, int>)Vtable(decoder)[13])(decoder, 0, &frame) < 0) return null;
            // IWICImagingFactory::CreateFormatConverter
            if (((delegate* unmanaged<nint, nint*, int>)Vtable(factory)[10])(factory, &converter) < 0) return null;

            // IWICFormatConverter::Initialize → 32bppPBGRA，就是 Skia 的 Bgra8888 premul
            var pbgra = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc910");
            if (((delegate* unmanaged<nint, nint, Guid*, int, nint, double, int, int>)Vtable(converter)[8])(
                    converter, frame, &pbgra, 0, 0, 0.0, 0) < 0) return null;

            uint width, height;
            if (((delegate* unmanaged<nint, uint*, uint*, int>)Vtable(converter)[3])(converter, &width, &height) < 0)
                return null;
            if (width == 0 || height == 0 || (long)width * height * 4 > int.MaxValue) return null;

            bitmap = new SKBitmap(new SKImageInfo((int)width, (int)height,
                SKColorType.Bgra8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb()));
            // IWICBitmapSource::CopyPixels：真正的解碼發生在這裡
            var hr = ((delegate* unmanaged<nint, void*, uint, uint, byte*, int>)Vtable(converter)[7])(
                converter, null, (uint)bitmap.RowBytes, (uint)bitmap.ByteCount, (byte*)bitmap.GetPixels());
            if (hr < 0) return null;

            var result = bitmap;
            bitmap = null;
            return result;
        }
        finally
        {
            bitmap?.Dispose();
            Release(converter);
            Release(frame);
            Release(decoder);
            Release(stream);
            Release(factory);
            if (initialized) CoUninitialize();
        }
    }
}
