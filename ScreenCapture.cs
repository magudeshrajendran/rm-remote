using System.Drawing.Imaging;
using static RMRemote.Native;

namespace RMRemote;

/// <summary>
/// Fast, dependency-free capture of the primary screen.
/// BitBlt into a DIB section, compare against the previous frame in 64px tiles,
/// merge changed tiles into horizontal strips, and JPEG-encode only those strips.
/// A static screen sends nothing at all.
/// </summary>
sealed unsafe class ScreenCapture : IDisposable
{
    const int Tile = 64;

    public readonly int Width, Height;
    readonly int left, top, stride;
    readonly IntPtr screenDC, memDC, hBmp, oldBmp;
    readonly byte* bits;
    readonly byte[] prev;
    readonly ImageCodecInfo jpeg;
    readonly EncoderParameters encParams;
    readonly MemoryStream encodeBuffer = new(256 * 1024);

    public ScreenCapture(long jpegQuality = 60)
    {
        var b = Screen.PrimaryScreen.Bounds;
        left = b.Left; top = b.Top; Width = b.Width; Height = b.Height;
        stride = Width * 4;

        screenDC = GetDC(IntPtr.Zero);
        memDC = CreateCompatibleDC(screenDC);
        var bmi = new BITMAPINFOHEADER
        {
            biSize = 40, biWidth = Width, biHeight = -Height, // negative = top-down rows
            biPlanes = 1, biBitCount = 32, biCompression = 0
        };
        hBmp = CreateDIBSection(screenDC, ref bmi, 0, out IntPtr p, IntPtr.Zero, 0);
        if (hBmp == IntPtr.Zero) throw new InvalidOperationException("CreateDIBSection failed");
        bits = (byte*)p;
        oldBmp = SelectObject(memDC, hBmp);
        prev = new byte[stride * Height];

        jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        encParams = new EncoderParameters(1);
        encParams.Param[0] = new EncoderParameter(Encoder.Quality, jpegQuality);
    }

    /// <summary>Captures the screen and returns JPEG strips for the regions that changed.</summary>
    public List<(Rectangle rect, byte[] jpg)> CaptureChanged(bool forceFull)
    {
        var result = new List<(Rectangle, byte[])>();
        BitBlt(memDC, 0, 0, Width, Height, screenDC, left, top, SRCCOPY);
        GdiFlush();

        int cols = (Width + Tile - 1) / Tile;
        var changed = new bool[cols];

        fixed (byte* pv = prev)
        {
            for (int y = 0; y < Height; y += Tile)
            {
                int h = Math.Min(Tile, Height - y);

                // 1. Which tiles in this row changed?
                for (int c = 0; c < cols; c++)
                {
                    int x = c * Tile, w = Math.Min(Tile, Width - x);
                    bool diff = forceFull;
                    for (int r = 0; r < h && !diff; r++)
                    {
                        int off = (y + r) * stride + x * 4;
                        diff = !new ReadOnlySpan<byte>(bits + off, w * 4)
                                .SequenceEqual(new ReadOnlySpan<byte>(pv + off, w * 4));
                    }
                    changed[c] = diff;
                }

                // 2. Merge runs of changed tiles into one strip each, encode, update reference
                for (int c = 0; c < cols; c++)
                {
                    if (!changed[c]) continue;
                    int start = c;
                    while (c + 1 < cols && changed[c + 1]) c++;
                    int x = start * Tile;
                    int w = Math.Min((c + 1) * Tile, Width) - x;

                    for (int r = 0; r < h; r++)
                    {
                        int off = (y + r) * stride + x * 4;
                        new ReadOnlySpan<byte>(bits + off, w * 4).CopyTo(new Span<byte>(pv + off, w * 4));
                    }
                    result.Add((new Rectangle(x, y, w, h), Encode(x, y, w, h)));
                }
            }
        }
        return result;
    }

    byte[] Encode(int x, int y, int w, int h)
    {
        // Bitmap wraps the DIB memory directly: no pixel copy before encoding.
        using var bmp = new Bitmap(w, h, stride, PixelFormat.Format32bppRgb, (IntPtr)(bits + y * stride + x * 4));
        encodeBuffer.SetLength(0);
        bmp.Save(encodeBuffer, jpeg, encParams);
        return encodeBuffer.ToArray();
    }

    public void Dispose()
    {
        SelectObject(memDC, oldBmp);
        DeleteObject(hBmp);
        DeleteDC(memDC);
        ReleaseDC(IntPtr.Zero, screenDC);
        encParams.Dispose();
    }
}
