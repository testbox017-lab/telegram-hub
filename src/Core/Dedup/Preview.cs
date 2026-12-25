using System.Numerics;
using StbImageSharp;

namespace Hub.Dedup;

/// <summary>Отпечаток крошечного превью, которое Telegram кладёт прямо в сообщение. Считается так же, как в версии на Python
/// (Pillow: серая картинка 9×8 фильтром Ланцоша), чтобы её накопленный кэш подходил и здесь.</summary>
public static class Preview
{
    // Общее для всех таких превью начало JPEG: Telegram его не присылает
    private static readonly byte[] Header = Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDACgcHiMeGSgjISMtKygwPGRBPDc3PHtYXUlkkYCZlo+AjIqgtObDoKrarYqMyP/L2u71////m8H////6/+b9//j/2wBDASstLTw1PHZBQXb4pYyl+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj4+Pj/wAARCAAAAAADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwA=");

    /// <summary>PhotoStrippedSize → обычный JPEG.</summary>
    public static byte[] ToJpeg(byte[] stripped)
    {
        if (stripped.Length < 3 || stripped[0] != 1) return stripped;
        byte[] jpeg = [.. Header, .. stripped.AsSpan(3), 0xFF, 0xD9];
        (jpeg[164], jpeg[166]) = (stripped[1], stripped[2]);
        return jpeg;
    }

    /// <summary>null — картинка не читается или почти однотонная: по такой нельзя судить о сходстве.</summary>
    public static ulong? Hash(byte[] image)
    {
        ImageResult img;
        try { img = ImageResult.FromMemory(image, ColorComponents.RedGreenBlue); }
        catch (Exception e) when (e is InvalidOperationException or IndexOutOfRangeException or ArgumentException or NullReferenceException) { return null; }
        var gray = new byte[img.Width * img.Height];
        for (var i = 0; i < gray.Length; i++)
            gray[i] = (byte)((img.Data[i * 3] * 19595 + img.Data[i * 3 + 1] * 38470 + img.Data[i * 3 + 2] * 7471 + 0x8000) >> 16);
        return HashGray(gray, img.Width, img.Height);
    }

    public static ulong? HashGray(byte[] gray, int width, int height)
    {
        double sum = 0, squares = 0;
        foreach (var p in gray) { sum += p; squares += p * (double)p; }
        var mean = sum / gray.Length;
        if (Math.Sqrt(Math.Max(0, squares / gray.Length - mean * mean)) < 8) return null;
        var small = Resize(gray, width, height, 9, 8);
        ulong h = 0;
        for (var r = 0; r < 8; r++)
            for (var c = 0; c < 8; c++)
                h = h << 1 | (small[r * 9 + c] > small[r * 9 + c + 1] ? 1UL : 0);
        return h;
    }

    public static int Distance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    // ---------------------------------------------------------------- уменьшение картинки, как в Pillow

    private const int Bits = 22;

    private static byte[] Resize(byte[] src, int w, int h, int toW, int toH)
    {
        if (w != toW)
        {
            var k = Weights(w, toW);
            var o = new byte[toW * h];
            for (var y = 0; y < h; y++)
                for (var x = 0; x < toW; x++)
                {
                    var (at, ws) = k[x];
                    var s = 1 << (Bits - 1);
                    for (var i = 0; i < ws.Length; i++) s += src[y * w + at + i] * ws[i];
                    o[y * toW + x] = (byte)Math.Clamp(s >> Bits, 0, 255);
                }
            (src, w) = (o, toW);
        }
        if (h != toH)
        {
            var k = Weights(h, toH);
            var o = new byte[w * toH];
            for (var y = 0; y < toH; y++)
                for (var x = 0; x < w; x++)
                {
                    var (at, ws) = k[y];
                    var s = 1 << (Bits - 1);
                    for (var i = 0; i < ws.Length; i++) s += src[(at + i) * w + x] * ws[i];
                    o[y * w + x] = (byte)Math.Clamp(s >> Bits, 0, 255);
                }
            src = o;
        }
        return src;
    }

    private static (int At, int[] Weights)[] Weights(int from, int to)
    {
        var scale = (double)from / to;
        var filter = Math.Max(scale, 1);
        var support = 3 * filter;
        var o = new (int, int[])[to];
        for (var x = 0; x < to; x++)
        {
            var center = (x + 0.5) * scale;
            var min = Math.Max(0, (int)(center - support + 0.5));
            var n = Math.Min(from, (int)(center + support + 0.5)) - min;
            var k = new double[n];
            for (var i = 0; i < n; i++) k[i] = Lanczos((i + min - center + 0.5) / filter);
            var total = k.Sum();
            o[x] = (min, [.. k.Select(v => v / total).Select(v => (int)(v * (1 << Bits) + (v < 0 ? -0.5 : 0.5)))]);
        }
        return o;
    }

    private static double Lanczos(double x) => x is >= -3 and < 3 ? Sinc(x) * Sinc(x / 3) : 0;
    private static double Sinc(double x) => x == 0 ? 1 : Math.Sin(x * Math.PI) / (x * Math.PI);
}
