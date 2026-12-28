using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using StoreTill.Client;

namespace StoreTill.Desktop;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    // A scanner types into whatever has the focus, so it has to go back to the barcode box after each click.
    private void BackToBarcode(object sender, RoutedEventArgs e) => BarcodeBox.Focus();

    private void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        // Lists inside the tabs raise this event too.
        if (e.OriginalSource != Tabs || DataContext is not TillViewModel till)
            return;
        if (RefundTab.IsSelected)
            till.Refunds.LoadCommand.Execute(null);
        else if (CashTab.IsSelected)
            till.Cash.OpenCommand.Execute(null);
        else
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => BarcodeBox.Focus());
    }
}
