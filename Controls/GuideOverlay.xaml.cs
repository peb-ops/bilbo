using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Bilbo.Models;

namespace Bilbo.Controls;

/// <summary>
/// Website-style guide: a card centered over the dimmed window listing every feature and shortcut, with a filter.
/// Esc (handled by the main window), the close button, or a click outside the card closes it.
/// </summary>
public partial class GuideOverlay : UserControl
{
    static readonly Duration OpenTime = TimeSpan.FromMilliseconds(170), CloseTime = TimeSpan.FromMilliseconds(110);

    public event Action? Closed;

    public GuideOverlay()
    {
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        SizeChanged += (_, _) => FitCard();
        Render("");
    }

    public bool IsOpen => Visibility == Visibility.Visible;

    public void Open()
    {
        if (IsOpen) { FilterBox.Focus(); return; }
        FilterBox.Text = "";
        Body.ScrollToTop();
        Visibility = Visibility.Visible;
        FitCard();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, OpenTime) { EasingFunction = ease });
        CardScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, OpenTime) { EasingFunction = ease });
        CardScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, OpenTime) { EasingFunction = ease });
        // After layout: the list was just re-rendered (filter cleared) while hidden.
        Dispatcher.BeginInvoke(() => { Body.ScrollToTop(); FilterBox.Focus(); }, DispatcherPriority.Input);
    }

    public void Close()
    {
        if (!IsOpen) return;
        var fade = new DoubleAnimation(Opacity, 0, CloseTime);
        fade.Completed += (_, _) =>
        {
            Visibility = Visibility.Collapsed;
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
        };
        BeginAnimation(OpacityProperty, fade);
        Closed?.Invoke();
    }

    /// <summary>The card takes most of the window, up to 1000 px wide; the list scrolls when it doesn't fit.</summary>
    void FitCard()
    {
        if (ActualWidth <= 0) return;
        Card.Width = Math.Max(300, Math.Min(1000, ActualWidth - 80));
        Card.MaxHeight = Math.Max(200, ActualHeight - 60);
    }

    void Render(string query)
    {
        var groups = ShortcutGuide.Filter(query);
        // Masonry: each group goes to the currently shortest column (by row count).
        var columns = new[] { new List<ShortcutGroup>(), new List<ShortcutGroup>(), new List<ShortcutGroup>() };
        var heights = new double[3];
        foreach (var g in groups)
        {
            int c = Array.IndexOf(heights, heights.Min());
            columns[c].Add(g);
            heights[c] += g.Items.Count + 2; // rows plus header/padding
        }
        Col0.ItemsSource = columns[0];
        Col1.ItemsSource = columns[1];
        Col2.ItemsSource = columns[2];
        NoMatch.Visibility = groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void FilterBox_TextChanged(object sender, TextChangedEventArgs e) => Render(FilterBox.Text);

    void Close_Click(object sender, RoutedEventArgs e) => Close();

    void Backdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == Backdrop) { Close(); e.Handled = true; }
    }
}
