using System.Windows.Media;
using ICompare.Core;
using ICompare.Core.Binary;
using ICompare.Core.Diff;
using ICompare.Core.Merge;
using ICompare.Core.Tables;

namespace ICompare.App.Controls;

/// <summary>What <see cref="DiffMap"/> needs to know about the rows next to it.</summary>
public abstract class Overview
{
    /// <summary>Raised when the rows or the differences changed.</summary>
    public event EventHandler? Changed;

    public abstract long RowCount { get; }

    public abstract int HunkCount { get; }

    /// <summary>Differences that must be visible even if there is one in every row.</summary>
    public virtual IEnumerable<int> UrgentHunks => [];

    /// <summary>True if some of the differences on screen do not count.</summary>
    public virtual bool HasUnimportant => false;

    /// <summary>The first difference that counts, from the given one on, or -1.</summary>
    public virtual int FindImportant(int hunk) => hunk;

    /// <summary>The first row of a difference.</summary>
    public abstract long GetHunkRow(int hunk);

    public abstract long GetHunkRowCount(int hunk);

    /// <summary>The first difference that starts after a row, or -1.</summary>
    public abstract int FindHunkAfter(long row);

    public abstract Brush GetMark(DiffColors colors, int hunk);

    protected void OnChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);
}

/// <summary>The differences of a text comparison or a merge.</summary>
internal sealed class TextOverview : Overview
{
    private readonly ITextSession _session;
    private RowLayout _layout;

    public TextOverview(ITextSession session)
    {
        _session = session;
        _layout = new RowLayout(session);
        session.Changed += OnChanged;
    }

    /// <summary>Where the rows are on screen.</summary>
    public RowLayout Layout
    {
        // After a change, the view may not have made a new one yet.
        private get => ReferenceEquals(_layout.Rows, _session.Rows) ? _layout : _layout = new RowLayout(_session);
        set
        {
            _layout = value;
            OnChanged(this, EventArgs.Empty);
        }
    }

    public override long RowCount => Layout.Count;

    public override int HunkCount => _session.Rows.HunkCount;

    public override IEnumerable<int> UrgentHunks =>
        _session is MergeSession { OpenCount: > 0 } merge ? Enumerable.Range(0, merge.Hunks.Length).Where(hunk => merge.Hunks[hunk].IsOpen) : [];

    // With only the differences, those that do not count are hidden.
    public override bool HasUnimportant => _session is TextCompareSession { ShowsOnlyDifferences: false, Diff.UnimportantCount: > 0 };

    public override int FindImportant(int hunk) => _session is TextCompareSession { Diff: var diff } ? diff.FindImportant(hunk, 1) : hunk;

    public override long GetHunkRow(int hunk) => Layout.GetStart(_session.Rows.GetHunkRow(hunk));

    public override long GetHunkRowCount(int hunk)
    {
        long row = _session.Rows.GetHunkRow(hunk);
        return Layout.GetStart(row + _session.Rows.GetHunkRowCount(hunk)) - Layout.GetStart(row);
    }

    public override int FindHunkAfter(long row) => _session.Rows.FindHunkAfter(row < 0 ? row : Layout[row].Row);

    public override Brush GetMark(DiffColors colors, int hunk) => _session switch
    {
        MergeSession merge => colors.GetMergeColors(merge.Hunks[hunk].State).Mark,
        TextCompareSession { Diff.Hunks: var hunks } => hunks[hunk] switch
        {
            { IsUnimportant: true } => colors.UnimportantMark,
            { RightCount: 0 } => colors.LeftOnlyMark,
            { LeftCount: 0 } => colors.RightOnlyMark,
            _ => colors.ChangedMark,
        },
        _ => colors.ChangedMark,
    };
}

/// <summary>The differences of a byte by byte comparison.</summary>
internal sealed class HexOverview : Overview
{
    private readonly BinaryCompareSession _session;

    public HexOverview(BinaryCompareSession session)
    {
        _session = session;
        session.RowsChanged += OnChanged;
    }

    public override long RowCount => _session.Rows.RowCount;

    public override int HunkCount => _session.Diff.Hunks.Length;

    public override long GetHunkRow(int hunk) => _session.Rows.GetRow(_session.Layout.GetHunkCell(hunk));

    public override long GetHunkRowCount(int hunk) =>
        _session.Rows.GetRow(_session.Layout.GetHunkCell(hunk) + _session.Diff.Hunks[hunk].CellCount - 1) - GetHunkRow(hunk) + 1;

    public override int FindHunkAfter(long row)
    {
        if (row < 0) return _session.Layout.FindHunkAfter(-1);
        var (cell, count, _) = _session.Rows[row];
        return _session.Layout.FindHunkAfter(cell + count - 1);
    }

    public override Brush GetMark(DiffColors colors, int hunk) => _session.Diff.Hunks[hunk] switch
    {
        { RightCount: 0 } => colors.LeftOnlyMark,
        { LeftCount: 0 } => colors.RightOnlyMark,
        _ => colors.ChangedMark,
    };
}

/// <summary>The differences between two tables.</summary>
internal sealed class TableOverview : Overview
{
    private readonly TableCompareSession _session;

    public TableOverview(TableCompareSession session)
    {
        _session = session;
        session.RowsChanged += OnChanged;
    }

    public override long RowCount => _session.Rows.RowCount;

    public override int HunkCount => _session.Rows.HunkCount;

    public override long GetHunkRow(int hunk) => _session.Rows.GetHunkRow(hunk);

    public override long GetHunkRowCount(int hunk) => _session.Rows.GetHunkRowCount(hunk);

    public override int FindHunkAfter(long row) => _session.Rows.FindHunkAfter(row);

    public override Brush GetMark(DiffColors colors, int hunk) => colors.GetMark(_session.Diff.HunkKinds[hunk]);
}
