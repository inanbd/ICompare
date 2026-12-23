using System.Windows;
using ICompare.Core;
using Microsoft.Win32;

namespace ICompare.App.Controls;

/// <summary>Base for elements that draw a session and share its scroll position.</summary>
public abstract class DiffElement : FrameworkElement
{
    public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(
        nameof(Session), typeof(TextCompareSession), typeof(DiffElement),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSessionPropertyChanged));

    public static readonly DependencyProperty TopRowProperty = DependencyProperty.Register(
        nameof(TopRow), typeof(double), typeof(DiffElement),
        new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            null, (element, value) => ((DiffElement)element).CoerceTopRow((double)value)));

    protected DiffElement()
    {
        Loaded += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            Attach(null, Session);
        };
        Unloaded += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            Attach(Session, null);
        };
    }

    public TextCompareSession? Session
    {
        get => (TextCompareSession?)GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    /// <summary>The first visible row. Always a whole number.</summary>
    public double TopRow
    {
        get => (double)GetValue(TopRowProperty);
        set => SetValue(TopRowProperty, value);
    }

    /// <summary>Called when another session is shown or the current one was edited.</summary>
    protected virtual void OnSessionChanged() => InvalidateVisual();

    protected virtual double CoerceTopRow(double value) => Math.Max(0, Math.Floor(value));

    private static void OnSessionPropertyChanged(DependencyObject element, DependencyPropertyChangedEventArgs e) =>
        ((DiffElement)element).Attach((TextCompareSession?)e.OldValue, (TextCompareSession?)e.NewValue);

    private void Attach(TextCompareSession? old, TextCompareSession? current)
    {
        if (old is not null) old.Changed -= OnSessionEdited;
        if (current is not null)
        {
            // Loaded can be raised more than once, so never subscribe twice.
            current.Changed -= OnSessionEdited;
            current.Changed += OnSessionEdited;
        }

        OnSessionChanged();
    }

    private void OnSessionEdited(object? sender, EventArgs e) => OnSessionChanged();

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.BeginInvoke(InvalidateVisual);
}
