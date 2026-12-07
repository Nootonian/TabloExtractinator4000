using System.Windows;
using System.Windows.Input;
using TabloExtractinator4000.ViewModels;

namespace TabloExtractinator4000.Views;

public partial class ScheduleView : System.Windows.Controls.UserControl
{
    public ScheduleView() => InitializeComponent();

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Ignore double-clicks on the header or scroll bar.
        if (System.Windows.Controls.ItemsControl.ContainerFromElement(
                (System.Windows.Controls.ItemsControl)sender, (DependencyObject)e.OriginalSource) != null)
            Open(sender);
    }

    private void OnResultKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Open(sender);
    }

    private async void OnAiringDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ScheduleViewModel vm &&
            ((FrameworkElement)sender).DataContext is UpcomingRow row)
            await vm.ShowAiringAsync(row);
    }

    private void Open(object sender)
    {
        if (DataContext is ScheduleViewModel vm &&
            ((System.Windows.Controls.ListView)sender).SelectedItem is ProgramRow program)
            new ProgramWindow(vm, program) { Owner = Window.GetWindow(this) }.ShowDialog();
    }
}
