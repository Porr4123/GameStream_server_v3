using System.Runtime.InteropServices;

namespace GameStream.Server.Web;

/// <summary>Decodificador de JPEG que roda dentro do servidor (GDI+ do Windows, via P/Invoke): sem processo extra e sem o atraso de quadros do ffmpeg.</summary>
internal sealed class GdiPlusJpeg : IDisposable
{
    // JPEG 16x16 usado só para conferir, ao iniciar, que o decodificador funciona neste Windows.
    private const string SelfTestJpegBase64 =
        "/9j/4AAQSkZJRgABAgAAAQABAAD//gAQTGF2YzYwLjMxLjEwMgD/2wBDAAgKCgsKCw0NDQ0NDRAPEBAQEBAQEBAQEBASEhIVFRUSEhIQEBISFBQVFRcXFxUVFRUXFxkZGR4eHBwjIyQrKzP/xABxAAEBAAAAAAAAAAAAAAAAAAAFBgEBAAMBAAAAAAAAAAAAAAAABgIDAQQQAAMAAgIBBAIDAQAAAAAAAAMCAQQRBRIABiExE0FCFCMyIhEAAQQCAQQCAwEAAAAAAAAAAQQDAhEFEiExFAATFQZBIzJC/8AAEQgAEAAQAwESAAISAAMSAP/aAAwDAQACEQMRAD8AmbjH4XgcQgjOIxxJkUgSOtilqEGsaRLLBl08n7WzdmvKHJHh8nwmCv8AOxxQQMfHZuyPJ9SDTs39i9e1Hfa/G9buvFOCxGOVu+xSmZUmQIp+EXYAc9ITBh/gGyNhzRrw5hPsqthcEjeJffIs7RnO9eblqE8uBsLN1081OqmtbykHYtn4ptJBHIRqTfeOFx+d3/c6jC+KhGhW0r58k07gPkyw3PIwyQTSjNuJjGEUchGUgYh0OAynGJIMREyA5vxXl+TT0vyAj44RDApE+4IhJIw79av0WUcjxXdk/wCpO+u254J6kx83nMs+MmJkD660yjIXt/i+yxF/Cb+b7XwZgspkFcdVKtQoEuvuck6eN6ouGRHQdCLoX4kxX11CkSFQxmEywwFltuLdi9qBMVE6uzXH48vSJWlbuZde3cljey7IFxz1p+6BD+jYmG/2UNrieeevk/rihOpnlGlTzSB3IBIfS9OIca7YE1rMtynsDfSNDnnz/9k=";

    private const uint PixelFormat32bppRGB = 0x00022009;

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInput { public uint Version; public IntPtr Callback; public int SuppressThread; public int SuppressCodecs; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GpRect { public int X, Y, W, H; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapData { public uint Width, Height; public int Stride; public int PixelFormat; public IntPtr Scan0; public IntPtr Reserved; }

    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out IntPtr token, ref StartupInput input, IntPtr output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(IntPtr token);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateBitmapFromStream(IntPtr stream, out IntPtr bitmap);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageWidth(IntPtr image, out uint width);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageHeight(IntPtr image, out uint height);
    [DllImport("gdiplus.dll")] private static extern int GdipBitmapLockBits(IntPtr bitmap, ref GpRect rect, uint flags, uint format, ref BitmapData data);
    [DllImport("gdiplus.dll")] private static extern int GdipBitmapUnlockBits(IntPtr bitmap, ref BitmapData data);
    [DllImport("gdiplus.dll")] private static extern int GdipDisposeImage(IntPtr image);
    [DllImport("shlwapi.dll")] private static extern IntPtr SHCreateMemStream(byte[] init, uint size);

    private IntPtr _token;

    private GdiPlusJpeg() { }

    /// <summary>null se não for Windows ou se o teste interno falhar (aí o chamador usa o ffmpeg).</summary>
    public static GdiPlusJpeg? TryCreate(out string why)
    {
        why = "";
        if (!OperatingSystem.IsWindows()) { why = "não é Windows"; return null; }
        GdiPlusJpeg? dec = null;
        try
        {
            dec = new GdiPlusJpeg();
            var input = new StartupInput { Version = 1 };
            int st = GdiplusStartup(out dec._token, ref input, IntPtr.Zero);
            if (st != 0) { why = $"GdiplusStartup devolveu {st}"; return null; }

            var buf = new byte[16 * 16 * 4];
            if (!dec.TryDecode(Convert.FromBase64String(SelfTestJpegBase64), buf, out int w, out int h) || w != 16 || h != 16)
            { why = $"teste de decodificação falhou ({w}x{h})"; dec.Dispose(); return null; }
            // a imagem de teste não é toda preta
            bool any = false;
            for (int i = 0; i < buf.Length; i += 4) if (buf[i] != 0 || buf[i + 1] != 0 || buf[i + 2] != 0) { any = true; break; }
            if (!any) { why = "teste de decodificação devolveu imagem preta"; dec.Dispose(); return null; }
            return dec;
        }
        catch (Exception ex)
        {
            why = ex.GetType().Name + ": " + ex.Message;
            try { dec?.Dispose(); } catch { /* ignora */ }
            return null;
        }
    }

    /// <summary>Decodifica para BGRX (4 bytes por pixel, de cima para baixo) em <paramref name="dest"/>. false se não coube ou falhou.</summary>
    public bool TryDecode(byte[] jpeg, byte[] dest, out int width, out int height)
    {
        width = height = 0;
        IntPtr stream = SHCreateMemStream(jpeg, (uint)jpeg.Length);
        if (stream == IntPtr.Zero) return false;
        IntPtr bmp = IntPtr.Zero;
        try
        {
            if (GdipCreateBitmapFromStream(stream, out bmp) != 0 || bmp == IntPtr.Zero) return false;
            if (GdipGetImageWidth(bmp, out uint w) != 0 || GdipGetImageHeight(bmp, out uint h) != 0) return false;
            width = (int)w; height = (int)h;
            if (w == 0 || h == 0 || (long)w * h * 4 > dest.Length) return false;

            var rect = new GpRect { X = 0, Y = 0, W = (int)w, H = (int)h };
            var data = new BitmapData();
            if (GdipBitmapLockBits(bmp, ref rect, 1 /* leitura */, PixelFormat32bppRGB, ref data) != 0) return false;
            try
            {
                int row = (int)w * 4;
                if (data.Stride == row)
                    Marshal.Copy(data.Scan0, dest, 0, row * (int)h);
                else
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), dest, y * row, row);
            }
            finally { GdipBitmapUnlockBits(bmp, ref data); }
            return true;
        }
        finally
        {
            if (bmp != IntPtr.Zero) GdipDisposeImage(bmp);
            Marshal.Release(stream);
        }
    }

    public void Dispose()
    {
        if (_token != IntPtr.Zero) { try { GdiplusShutdown(_token); } catch { /* ignora */ } _token = IntPtr.Zero; }
    }
}
