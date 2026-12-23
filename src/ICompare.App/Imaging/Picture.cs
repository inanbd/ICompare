using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICompare.App.ViewModels;
using ICompare.Core.Images;
using ICompare.Core.Text;

namespace ICompare.App.Imaging;

/// <summary>One page of a picture file, read with the codecs of Windows.</summary>
public sealed class Picture
{
    /// <summary>Two pictures of this size need about 4 GB.</summary>
    private const long MaxPixels = 250_000_000;

    private static readonly PixelImage NoPixels = new(0, 0, []);

    private Picture(PixelImage pixels, string format, int pageCount, FileStamp? stamp)
    {
        Pixels = pixels;
        Format = format;
        PageCount = pageCount;
        Stamp = stamp;
        if (pixels.Width == 0) return;
        Bitmap = CreateBitmap(pixels.Width, pixels.Height, pixels.Pixels);
        IsOpaque = !((ReadOnlySpan<uint>)pixels.Pixels).ContainsAnyInRange(0u, 0xFEFFFFFFu);
    }

    public PixelImage Pixels { get; }

    /// <summary>The same pixels for the screen. Null if there is no such page.</summary>
    public BitmapSource? Bitmap { get; }

    /// <summary>True if nothing behind the picture can be seen through it.</summary>
    public bool IsOpaque { get; }

    /// <summary>What kind of file it is, and how large.</summary>
    public string Format { get; }

    /// <summary>0 if there is no file.</summary>
    public int PageCount { get; }

    /// <summary>The version of the file that was read. Null if there is no file.</summary>
    public FileStamp? Stamp { get; }

    /// <summary>Reads a page of a file. A page that does not exist is an empty picture.</summary>
    /// <exception cref="NotSupportedException">Windows cannot read the file as a picture.</exception>
    public static Picture Load(string path, int page)
    {
        if (NoFile.Is(path)) return new Picture(NoPixels, "", 0, null);
        var stamp = FileStamp.Read(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length == 0) return new Picture(NoPixels, "Empty file", 0, stamp);

        var start = new byte[32];
        file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        file.Position = 0;
        string name = ImageFormats.Detect(start) ?? "Picture", size = FolderTexts.FormatSize(file.Length);
        try
        {
            var decoder = BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);

            // The pages of an icon are sizes of the same picture, in any order. Those of an animation only make sense together.
            var pages = decoder switch
            {
                IconBitmapDecoder => [.. decoder.Frames.OrderByDescending(frame => frame.PixelWidth).ThenByDescending(frame => frame.Format.BitsPerPixel)],
                GifBitmapDecoder => [decoder.Frames[0]],
                _ => (IReadOnlyList<BitmapFrame>)decoder.Frames,
            };
            if (page >= pages.Count) return new Picture(NoPixels, $"{name}  {size}", pages.Count, stamp);
            var pixels = ReadPixels(pages[page]);
            return new Picture(pixels, $"{name}  {pixels.Width} × {pixels.Height}  {size}", pages.Count, stamp);
        }
        catch (Exception e) when (e is NotSupportedException { InnerException: not null } or FileFormatException or COMException or ArgumentException or OverflowException or InvalidOperationException)
        {
            throw new NotSupportedException($"Windows cannot read {Path.GetFileName(path)} as a picture.", e);
        }
    }

    /// <summary>Makes a picture for the screen that all threads can use.</summary>
    public static BitmapSource CreateBitmap(int width, int height, uint[] pixels)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * sizeof(uint));
        bitmap.Freeze();
        return bitmap;
    }

    private static PixelImage ReadPixels(BitmapFrame frame)
    {
        int width = frame.PixelWidth, height = frame.PixelHeight;
        if ((long)width * height > MaxPixels) throw new NotSupportedException($"The picture has more than {MaxPixels / 1_000_000} million pixels.");
        var pixels = new uint[width * height];
        new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0).CopyPixels(pixels, width * sizeof(uint), 0);
        return new PixelImage(width, height, pixels).Orient(GetOrientation(frame));
    }

    private static int GetOrientation(BitmapFrame frame)
    {
        try
        {
            return (frame.Metadata as BitmapMetadata)?.GetQuery("System.Photo.Orientation") is ushort orientation ? orientation : 1;
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or InvalidOperationException or COMException or IOException)
        {
            // Not all formats have this, and it can be damaged.
            return 1;
        }
    }
}
