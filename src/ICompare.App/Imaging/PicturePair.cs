using System.Windows.Media.Imaging;
using ICompare.Core;
using ICompare.Core.Folders;
using ICompare.Core.Images;
using ICompare.Core.Text;

namespace ICompare.App.Imaging;

/// <summary>The same page of two picture files, and how they differ.</summary>
public sealed class PicturePair
{
    /// <summary>A strong pink that is rare in pictures.</summary>
    private const uint HighlightColor = 0xFF00A0;

    private readonly string _leftPath, _rightPath;

    private PicturePair(string leftPath, string rightPath, int page, Picture left, Picture right, CancellationToken cancellationToken)
    {
        (_leftPath, _rightPath, Page, Left, Right) = (leftPath, rightPath, page, left, right);
        Diff = ImageDiff.Create(left.Pixels, right.Pixels, cancellationToken);
        HaveSamePixels = Diff.Find(0, cancellationToken).PixelCount == 0;
        AreFilesEqual = HaveSamePixels && left.Stamp?.Length == right.Stamp?.Length && left.PageCount > 0
            && ContentComparer.AreEqual(leftPath, rightPath, null, cancellationToken);
    }

    /// <summary>Counted from 0.</summary>
    public int Page { get; }

    public Picture Left { get; }

    public Picture Right { get; }

    public ImageDiff Diff { get; }

    /// <summary>True if the pictures look exactly the same.</summary>
    public bool HaveSamePixels { get; }

    /// <summary>True if there is not even a difference in what cannot be seen, such as the date a photo was taken.</summary>
    public bool AreFilesEqual { get; }

    public int PageCount => Math.Max(Left.PageCount, Right.PageCount);

    public static PicturePair Load(string left, string right, int page, CancellationToken cancellationToken)
    {
        Picture leftPicture = null!, rightPicture = null!;
        Exception? error = null;
        Parallel.Invoke(() => Read(left, ref leftPicture), () => Read(right, ref rightPicture));
        if (error is not null) throw error;
        cancellationToken.ThrowIfCancellationRequested();
        return new PicturePair(left, right, page, leftPicture, rightPicture, cancellationToken);

        void Read(string path, ref Picture picture)
        {
            try
            {
                picture = Picture.Load(path, page);
            }
            catch (Exception e)
            {
                error = e;
            }
        }
    }

    public Picture Get(CompareSide side) => side == CompareSide.Left ? Left : Right;

    /// <summary>Finds the differences above a tolerance, and paints them.</summary>
    public (ImageDifferences Differences, BitmapSource Highlight) Find(int tolerance, CancellationToken cancellationToken)
    {
        var differences = Diff.Find(tolerance, cancellationToken);
        return (differences, Picture.CreateBitmap(Diff.Width, Diff.Height, Diff.Paint(tolerance, HighlightColor)));
    }

    /// <summary>Looks for changes made by other programs.</summary>
    public bool IsChangedOnDisk() => IsChanged(_leftPath, Left) || IsChanged(_rightPath, Right);

    private static bool IsChanged(string path, Picture picture) => !NoFile.Is(path) && FileStamp.Read(path) != picture.Stamp;
}
