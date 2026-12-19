using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using IndexTTSStudio.ViewModels;

namespace IndexTTSStudio.Views.Pages;

public partial class VoiceLibraryPage : System.Windows.Controls.Page
{
    public VoiceLibraryPage(VoiceLibraryViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }

    /// <summary>
    /// The description, script and candidate boxes each have their own scroller, and WPF lets them
    /// swallow the mouse wheel even when they have nothing left to scroll, so the page got stuck
    /// whenever the pointer was over one. The inner box scrolls while it can; otherwise the page does.
    /// </summary>
    private void PageScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node != null && node != PageScroller; node = ParentOf(node))
        {
            if (node is ScrollViewer inner && CanScroll(inner, e.Delta)) return;
        }

        PageScroller.ScrollToVerticalOffset(PageScroller.VerticalOffset - e.Delta / 3.0);
        e.Handled = true;
    }

    private static bool CanScroll(ScrollViewer sv, int delta) =>
        delta > 0 ? sv.VerticalOffset > 0 : sv.VerticalOffset < sv.ScrollableHeight;

    private static DependencyObject? ParentOf(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);
}
