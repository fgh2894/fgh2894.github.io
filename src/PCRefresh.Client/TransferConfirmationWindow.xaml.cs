using System.Windows;

namespace PCRefresh.Client;

public partial class TransferConfirmationWindow : Window
{
    public TransferConfirmationWindow(
        IReadOnlyList<object> userItems,
        IReadOnlyList<object> diskItems,
        string summary)
    {
        InitializeComponent();
        UserItemsGrid.ItemsSource = userItems;
        DiskItemsGrid.ItemsSource = diskItems;
        SummaryText.Text = summary;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
