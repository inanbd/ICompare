using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using ICompare.App.ViewModels;
using ICompare.Core;
using ICompare.Core.Folders;

namespace ICompare.App.Controls;

/// <summary>
/// Draws two folder trees side by side in one element, so that a pair of items is always at the same height.
/// What is open and selected is decided by <see cref="FolderBrowser"/>.
/// </summary>
public sealed class FolderSurface : RowSurface
{
    private const double CenterWidth = 48;
    private const double CellPadding = 8;
    private const double Indent = 18;
    private const double ExpanderWidth = 18;
    private const double IconWidth = 22;
    private const double SizeWidth = 100;
    private const double DateWidth = 150;
    private const double MinNameWidth = 140;

    // Between a heading and the middle of the arrow that shows the order.
    private const double ArrowDistance = 11;

    // How long the user can pause while typing the beginning of a name.
    private static readonly TimeSpan TypingPause = TimeSpan.FromSeconds(1);

    public static readonly DependencyProperty BrowserProperty = DependencyProperty.Register(
        nameof(Browser), typeof(FolderBrowser), typeof(FolderSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnBrowserChanged));

    public static readonly DependencyProperty OpenCommandProperty = DependencyProperty.Register(
        nameof(OpenCommand), typeof(ICommand), typeof(FolderSurface));

    public static readonly DependencyProperty DeleteCommandProperty = DependencyProperty.Register(
        nameof(DeleteCommand), typeof(ICommand), typeof(FolderSurface));

    public static readonly DependencyProperty PickCommandProperty = DependencyProperty.Register(
        nameof(PickCommand), typeof(ICommand), typeof(FolderSurface));

    public static readonly DependencyProperty IsPickingProperty = DependencyProperty.Register(
        nameof(IsPicking), typeof(bool), typeof(FolderSurface),
        new PropertyMetadata(false, (element, e) => ((FolderSurface)element).Cursor = (bool)e.NewValue ? Cursors.Hand : null));

    private int _shownVersion;
    private int _shownCurrentRow;
    private FolderItem? _shownCurrent;
    private FolderItem? _shownTop;
    private string _typed = "";
    private long _lastTyped;
    private (SortColumn Column, CompareSide Side)? _hoveredHeading;

    public FolderSurface()
        : base("Segoe UI Variable Text, Segoe UI")
    {
    }

    public FolderBrowser? Browser
    {
        get => (FolderBrowser?)GetValue(BrowserProperty);
        set => SetValue(BrowserProperty, value);
    }

    public ICommand? OpenCommand
    {
        get => (ICommand?)GetValue(OpenCommandProperty);
        set => SetValue(OpenCommandProperty, value);
    }

    public ICommand? DeleteCommand
    {
        get => (ICommand?)GetValue(DeleteCommandProperty);
        set => SetValue(DeleteCommandProperty, value);
    }

    /// <summary>What to do with a <see cref="PickedItem"/> while <see cref="IsPicking"/> is true.</summary>
    public ICommand? PickCommand
    {
        get => (ICommand?)GetValue(PickCommandProperty);
        set => SetValue(PickCommandProperty, value);
    }

    /// <summary>True if the next click does not select an item, but answers a question.</summary>
    public bool IsPicking
    {
        get => (bool)GetValue(IsPickingProperty);
        set => SetValue(IsPickingProperty, value);
    }

    protected override long RowCount => Browser?.Rows.Count ?? 0;

    protected override long CurrentRow => Browser?.CurrentRow ?? 0;

    protected override double HeaderHeight => RowHeight + 6;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private static void OnBrowserChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var surface = (FolderSurface)element;
        var (old, current) = ((FolderBrowser?)e.OldValue, (FolderBrowser?)e.NewValue);
        if (old is not null) old.Changed -= surface.OnRowsChanged;
        double offset = surface._shownCurrentRow - surface.TopRow;
        bool wasVisible = offset >= 0 && offset < surface.ViewportRows;
        surface.UpdateScrollRange();
        if (current is null) return;

        current.Changed += surface.OnRowsChanged;
        bool isSame = old?.Session.Root.LeftName == current.Session.Root.LeftName && old?.Session.Root.RightName == current.Session.Root.RightName;
        if (!isSame) surface.TopRow = 0;
        else if (wasVisible) surface.TopRow = current.CurrentRow - offset;
        surface.Remember();
    }

    private void OnRowsChanged(object? sender, EventArgs e)
    {
        if (Browser is not { } browser) return;
        if (browser.Version != _shownVersion)
        {
            // Keep what the user looks at in place when rows above it come or go.
            double offset = _shownCurrentRow - TopRow;
            bool isCurrentVisible = offset >= 0 && offset < ViewportRows && ReferenceEquals(browser.Current, _shownCurrent);
            int topRow = isCurrentVisible || _shownTop is null ? -1 : browser.FindRow(_shownTop);
            UpdateScrollRange();
            if (isCurrentVisible) TopRow = browser.CurrentRow - offset;
            else if (topRow >= 0) TopRow = topRow;
        }

        if (!ReferenceEquals(browser.Current, _shownCurrent)) ScrollToCurrent();
        Remember();
        InvalidateVisual();
    }

    private void Remember()
    {
        _shownVersion = Browser!.Version;
        _shownCurrentRow = Browser.CurrentRow;
        _shownCurrent = Browser.Current;
    }

    private readonly record struct Pane(Rect Name, Rect Size, Rect Date)
    {
        public double Left => Name.X;
        public double Width => Name.Width + Size.Width + Date.Width;

        public Rect GetArea(SortColumn column) => column switch { SortColumn.Name => Name, SortColumn.Size => Size, _ => Date };
    }

    /// <summary>Divides one side into columns. Narrow windows show only the more important ones.</summary>
    private Pane GetPane(CompareSide side)
    {
        double width = Math.Max(0, Math.Floor((ActualWidth - CenterWidth) / 2));
        double left = side == CompareSide.Left ? 0 : width + CenterWidth;
        double date = width >= MinNameWidth + SizeWidth + DateWidth ? DateWidth : 0;
        double size = width >= MinNameWidth + SizeWidth ? SizeWidth : 0;
        double name = width - size - date;
        return new Pane(new Rect(left, 0, name, RowHeight), new Rect(left + name, 0, size, RowHeight), new Rect(left + name + size, 0, date, RowHeight));
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var colors = DiffColors.For(this);
        drawing.DrawRectangle(colors.Background, null, new Rect(RenderSize));
        if (Browser is not { } browser) return;

        Pane left = GetPane(CompareSide.Left), right = GetPane(CompareSide.Right);
        drawing.DrawRectangle(colors.Gutter, null, new Rect(left.Width, 0, CenterWidth, ActualHeight));
        int first = (int)TopRow;
        int last = (int)Math.Min(RowCount - 1, first + Math.Ceiling((ActualHeight - HeaderHeight) / RowHeight));
        for (int index = first; index <= last; index++)
        {
            double y = GetRowTop(index);
            var (item, depth) = browser.Rows[index];
            var stripe = index % 2 == 1 ? colors.Stripe : null;
            DrawSide(drawing, colors, left, item, depth, CompareSide.Left, y, stripe);
            DrawSide(drawing, colors, right, item, depth, CompareSide.Right, y, stripe);
            if (stripe is not null) drawing.DrawRectangle(stripe, null, new Rect(left.Width, y, CenterWidth, RowHeight));
            DrawStatus(drawing, item, GetMark(colors, item.Status), left.Width + CenterWidth / 2, y);
            if (index == browser.CurrentRow && IsKeyboardFocused)
            {
                var pane = browser.Side == CompareSide.Left ? left : right;
                drawing.DrawRectangle(null, new Pen(colors.Accent, 1), new Rect(pane.Left + 0.5, y + 0.5, Math.Max(0, pane.Width - 1), RowHeight - 1));
            }
        }

        if (RowCount == 0) drawing.DrawText(Format(GetEmptyText(browser), colors.LineNumber), new Point(CellPadding, HeaderHeight + RowHeight / 2));

        // The header comes last, so that it covers a row that is scrolled halfway out of view.
        drawing.DrawRectangle(colors.Gutter, null, new Rect(0, 0, ActualWidth, HeaderHeight));
        DrawHeader(drawing, colors, left, CompareSide.Left);
        DrawHeader(drawing, colors, right, CompareSide.Right);
        _shownTop = first < RowCount ? browser.Rows[first].Item : null;
    }

    /// <summary>Why there are no rows.</summary>
    private static string GetEmptyText(FolderBrowser browser) =>
        browser.Filter == ItemFilter.All ? browser.Session.Options.WantsOnlySomeFiles ? "No file fits the filters" : "There is nothing in these folders"
        : browser.Session.Root.GetCount(ItemStatus.Pending) > 0 ? "Nothing found yet"
        : browser.Filter == ItemFilter.Differences ? "There are no differences"
        : browser.Filter == ItemFilter.Same ? "Nothing is the same on both sides"
        : "There are no differences of this kind";

    private void DrawHeader(DrawingContext drawing, DiffColors colors, Pane pane, CompareSide side)
    {
        foreach (var column in Enum.GetValues<SortColumn>())
        {
            var area = pane.GetArea(column);
            if (area.Width == 0) continue;
            if (_hoveredHeading == (column, side)) drawing.DrawRectangle(colors.Gap, null, new Rect(area.X, 0, area.Width, HeaderHeight));
            if (column != SortColumn.Name) drawing.DrawRectangle(colors.Gap, null, new Rect(area.X, 0, 1, HeaderHeight));

            // An arrow up means that the smallest comes first.
            var text = Format(column.ToString(), Browser!.Side == side ? colors.Text : colors.LineNumber);
            bool isRightAligned = column == SortColumn.Size;
            double end = CellPadding + text.Width + ArrowDistance;
            DrawCell(drawing, text, area, 3, isRightAligned);
            if (Browser.Sort.IsBy(column, side)) DrawIcon(drawing, Browser.Sort.IsDescending ? "\uE70D" : "\uE70E", 9, colors.Accent, isRightAligned ? area.Right - end : area.X + end, 3);
        }
    }

    private (SortColumn Column, CompareSide Side)? GetHeadingAt(Point position)
    {
        if (Browser is null || position.Y < 0 || position.Y >= HeaderHeight) return null;
        var side = GetSide(position);
        var pane = GetPane(side);
        foreach (var column in Enum.GetValues<SortColumn>())
        {
            var area = pane.GetArea(column);
            if (position.X >= area.X && position.X < area.Right) return (column, side);
        }

        return null;
    }

    /// <summary>The middle of a heading, for example to click it in a test.</summary>
    internal Point GetHeadingPosition(SortColumn column, CompareSide side)
    {
        var area = GetPane(side).GetArea(column);
        return new Point(area.X + area.Width / 2, HeaderHeight / 2);
    }

    /// <summary>Shows that a heading can be clicked.</summary>
    internal void Hover(Point? position)
    {
        var heading = position is { } point ? GetHeadingAt(point) : null;
        if (heading == _hoveredHeading) return;
        _hoveredHeading = heading;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Hover(e.GetPosition(this));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        Hover(null);
    }

    private void DrawSide(DrawingContext drawing, DiffColors colors, Pane pane, FolderItem item, int depth, CompareSide side, double y, Brush? stripe)
    {
        var area = new Rect(pane.Left, y, pane.Width, RowHeight);
        bool isSelected = Browser!.IsSelected(item, side);
        var background = !item.Exists(side) ? colors.Gap : isSelected ? colors.Selection : item switch
        {
            { IsIgnored: true } => null,
            { Status: ItemStatus.LeftOnly } => colors.LeftOnly,
            { Status: ItemStatus.RightOnly } => colors.RightOnly,

            // Folders with differences are marked by their icon, or half of the window would be yellow.
            not FolderNode when IsChanged(item.Status) => colors.Changed,
            _ => null,
        };
        if (background is not null) drawing.DrawRectangle(background, null, area);
        if (stripe is not null && background != colors.Selection) drawing.DrawRectangle(stripe, null, area);
        if (!item.Exists(side)) return;

        double x = pane.Name.X + CellPadding + depth * Indent;
        drawing.PushClip(new RectangleGeometry(new Rect(pane.Name.X, y, pane.Name.Width, RowHeight)));
        var details = item.GetDetails(side);
        if (item is FolderNode folder)
        {
            if (folder.Children.Count > 0) DrawIcon(drawing, Browser.IsExpanded(folder) ? "\uE70D" : "\uE76C", 9, colors.LineNumber, x + ExpanderWidth / 2, y);
            DrawIcon(drawing, "\uE8B7", 14, GetMark(colors, folder.Status), x + ExpanderWidth + IconWidth / 2, y);
        }
        else
        {
            DrawIcon(drawing, details.IsLink ? "\uE71B" : "\uE8A5", 13, colors.LineNumber, x + ExpanderWidth + IconWidth / 2, y);
        }

        drawing.Pop();
        var textColor = item.IsIgnored && !isSelected ? colors.LineNumber : colors.Text;
        double nameX = x + ExpanderWidth + IconWidth - CellPadding + 2;
        DrawCell(drawing, Format(item.GetName(side)!, textColor), new Rect(nameX, 0, Math.Max(0, pane.Name.Right - nameX), RowHeight), y, false);

        // Folders are paler, because their size and date never decide what is different.
        long size = item.GetSize(side);
        if (item is FolderNode && !isSelected) textColor = colors.LineNumber;
        if (!details.IsLink && (size > 0 || item is not FolderNode)) DrawCell(drawing, Format(size.ToString("N0", CultureInfo.CurrentCulture), textColor), pane.Size, y, true);
        if (!details.HasDate) return;
        bool isNewer = item.Status == (side == CompareSide.Left ? ItemStatus.LeftNewer : ItemStatus.RightNewer);
        var date = Format(details.ModifiedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), isNewer && !isSelected ? colors.ChangedMark : textColor);
        if (isNewer) date.SetFontWeight(FontWeights.SemiBold);
        DrawCell(drawing, date, pane.Date, y, false);
    }

    private void DrawCell(DrawingContext drawing, FormattedText text, Rect column, double y, bool alignRight)
    {
        double width = column.Width - 2 * CellPadding;
        if (width < CharWidth) return;
        text.MaxTextWidth = width;
        text.MaxLineCount = 1;
        text.Trimming = TextTrimming.CharacterEllipsis;
        if (alignRight) text.TextAlignment = TextAlignment.Right;
        drawing.DrawText(text, new Point(column.X + CellPadding, y + (RowHeight - text.Height) / 2));
    }

    private void DrawStatus(DrawingContext drawing, FolderItem item, Brush brush, double centerX, double y)
    {
        // The same signs as in a text comparison, so that nobody has to rely on the colours.
        string sign = item.Status switch
        {
            ItemStatus.Pending => "…",
            ItemStatus.Same when item.IsSameText => "≈",
            ItemStatus.Same => "=",
            ItemStatus.LeftOnly => "−",
            ItemStatus.RightOnly => "+",
            ItemStatus.Unreadable => "!",
            ItemStatus.Ignored => "○",
            _ => "≠",
        };
        var text = Format(sign, brush);
        if (item.Status is not (ItemStatus.Same or ItemStatus.Ignored)) text.SetFontWeight(FontWeights.Bold);
        drawing.DrawText(text, new Point(centerX - text.Width / 2, y + (RowHeight - text.Height) / 2));
    }

    private static Brush GetMark(DiffColors colors, ItemStatus status) => status switch
    {
        ItemStatus.LeftOnly or ItemStatus.Unreadable => colors.LeftOnlyMark,
        ItemStatus.RightOnly => colors.RightOnlyMark,
        ItemStatus.Pending or ItemStatus.Same or ItemStatus.Ignored => colors.LineNumber,
        _ => colors.ChangedMark,
    };

    private static bool IsChanged(ItemStatus status) => status is ItemStatus.Different or ItemStatus.LeftNewer or ItemStatus.RightNewer;

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        e.Handled = true;
        Press(e.GetPosition(this), e.ClickCount, Keyboard.Modifiers);
    }

    /// <summary>Handles a click with the left mouse button.</summary>
    internal void Press(Point position, int clicks, ModifierKeys modifiers)
    {
        if (GetHeadingAt(position) is { } heading)
        {
            // What comes first now is what the user wants to see.
            Browser!.SortBy(heading.Column, heading.Side);
            TopRow = 0;
            return;
        }

        if (GetRowAt(position) is not { } row) return;
        var side = GetSide(position);
        var (item, depth) = Browser!.Rows[row];
        double x = position.X - GetPane(side).Left - CellPadding - depth * Indent;
        if (item is FolderNode folder && item.Exists(side) && x >= 0 && x < ExpanderWidth)
        {
            Browser.SetExpanded(folder, !Browser.IsExpanded(folder));
        }
        else if (IsPicking)
        {
            Pick(item, side);
        }
        else if (clicks == 2 && modifiers == ModifierKeys.None && side == Browser.Side)
        {
            if (OpenCommand?.CanExecute(null) == true) OpenCommand.Execute(null);
        }
        else
        {
            Browser.Select(row, side, GetMode(modifiers));
        }
    }

    private void Pick(FolderItem item, CompareSide side)
    {
        if (item.Exists(side)) PickCommand?.Execute(new PickedItem(item, side));
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        Focus();
        PressRight(e.GetPosition(this));
    }

    /// <summary>Handles a click with the right mouse button, which opens the menu.</summary>
    internal void PressRight(Point position)
    {
        // Keep the selection if it was clicked, so that the menu applies to all of it.
        if (GetRowAt(position) is { } row && !Browser!.IsSelected(Browser.Rows[row].Item, GetSide(position))) Browser.Select(row, GetSide(position));
    }

    private int? GetRowAt(Point position) => RowCount == 0 || position.Y < HeaderHeight || IsBelowRows(position) ? null : (int)GetRow(position);

    private CompareSide GetSide(Point position) => position.X < ActualWidth / 2 ? CompareSide.Left : CompareSide.Right;

    private static SelectionMode GetMode(ModifierKeys modifiers) =>
        modifiers.HasFlag(ModifierKeys.Shift) ? SelectionMode.Extend
        : modifiers.HasFlag(ModifierKeys.Control) ? SelectionMode.Toggle
        : SelectionMode.Replace;

    /// <summary>The middle of an item's name, for example to click it in a test.</summary>
    internal Point GetNamePosition(FolderItem item, CompareSide side)
    {
        int row = Browser!.FindRow(item);
        return new Point(GetPane(side).Left + CellPadding + Browser.Rows[row].Depth * Indent + ExpanderWidth + IconWidth + 5, GetRowTop(row) + RowHeight / 2);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || RowCount == 0 || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) return;
        e.Handled = HandleKey(e.Key, Keyboard.Modifiers);
    }

    /// <summary>Returns false if the key means nothing here.</summary>
    internal bool HandleKey(Key key, ModifierKeys modifiers)
    {
        var browser = Browser!;
        int page = (int)ViewportRows;
        switch (key)
        {
            case Key.Up: Move(-1); break;
            case Key.Down: Move(1); break;
            case Key.PageUp when modifiers != ModifierKeys.Control: Move(-page); break;
            case Key.PageDown when modifiers != ModifierKeys.Control: Move(page); break;
            case Key.Home: Move(-browser.Rows.Count); break;
            case Key.End: Move(browser.Rows.Count); break;
            case Key.Left: browser.MoveOut(); break;
            case Key.Right: browser.MoveIn(); break;
            // Leaves the list only at its end, like between two controls.
            case Key.Tab when modifiers == ModifierKeys.None && browser.Side == CompareSide.Left: browser.SelectSide(CompareSide.Right); break;
            case Key.Tab when modifiers == ModifierKeys.Shift && browser.Side == CompareSide.Right: browser.SelectSide(CompareSide.Left); break;
            case Key.A when modifiers == ModifierKeys.Control: browser.SelectAll(); break;
            case Key.Space when modifiers == ModifierKeys.Control: browser.Select(browser.CurrentRow, SelectionMode.Toggle); break;
            case Key.Enter when IsPicking && browser.Current is { } item: Pick(item, browser.Side); break;
            case Key.Enter when OpenCommand?.CanExecute(null) == true: OpenCommand.Execute(null); break;
            case Key.Delete when DeleteCommand?.CanExecute(null) == true: DeleteCommand.Execute(null); break;
            default: return false;
        }

        return true;

        void Move(int rows) =>
            browser.Select(browser.CurrentRow + rows, modifiers.HasFlag(ModifierKeys.Shift) ? SelectionMode.Extend : SelectionMode.Replace);
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        string text = string.Concat(e.Text.Where(c => !char.IsControl(c)));
        if (Browser is not { } browser || text.Length == 0) return;
        e.Handled = true;

        // Typing goes to the item that starts with the text. The same letter again goes to the next one.
        long now = Environment.TickCount64;
        bool isNew = now - _lastTyped > TypingPause.TotalMilliseconds;
        _lastTyped = now;
        bool isRepeated = !isNew && _typed == text;
        _typed = isNew || isRepeated ? text : _typed + text;
        browser.GoToName(_typed, skipCurrent: isRepeated || (isNew && browser.SelectedCount > 0));
    }

    /// <summary>Lets screen readers read the current row.</summary>
    private sealed class Peer(FolderSurface owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tree;

        protected override string GetClassNameCore() => nameof(FolderSurface);

        protected override bool IsKeyboardFocusableCore() => true;

        protected override string GetNameCore() =>
            owner.Browser is { Current: { } item, Side: var side } ? $"{item.GetName(side) ?? item.Name}. {(side == CompareSide.Left ? "Left" : "Right")} side. {FolderTexts.Describe(item)}" : "Comparison";
    }
}
