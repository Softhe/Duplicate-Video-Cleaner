using System.Windows;
using System.Windows.Controls;

namespace DuplicateVideoCleaner.Views;

public partial class ReviewPage : UserControl
{
    public ReviewPage()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Dispatcher.BeginInvoke(() => GroupList.Focus(), System.Windows.Threading.DispatcherPriority.Input);
        };
        // Ctrl+F moves to the group search; Esc in the search box returns to the list.
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.F && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.Escape && SearchBox.IsKeyboardFocusWithin)
            {
                GroupList.Focus();
                e.Handled = true;
            }
        };
    }

    // The overflow menu opens on click (and keyboard), not only on right-click.
    private void OnMoreClick(object sender, RoutedEventArgs e) => OpenMenu((Button)sender);

    internal static void OpenMenu(Button button)
    {
        if (button.ContextMenu is not { } menu) return;
        menu.PlacementTarget = button;
        menu.DataContext = button.DataContext;
        menu.IsOpen = true;
    }
}
