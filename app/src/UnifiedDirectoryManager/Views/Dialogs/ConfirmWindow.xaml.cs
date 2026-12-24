using System.Windows;

namespace UnifiedDirectoryManager.Views.Dialogs;

public partial class ConfirmWindow : Window
{
    /// <param name="offerLog">Show the "Save a log of these changes" checkbox, unticked.</param>
    public ConfirmWindow(string title, string heading, IEnumerable<string> lines, bool offerLog = false)
    {
        InitializeComponent();
        Title = title;
        Heading.Text = heading;
        Lines.ItemsSource = lines.ToList();
        if (offerLog) LogCheck.Visibility = Visibility.Visible;
        this.FixLazyRender();
    }

    /// <summary>True when the operator ticked the log checkbox. Always false when it was not offered.</summary>
    public bool SaveLog => LogCheck.IsChecked == true;

    private void OnOk(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
