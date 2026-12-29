using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using StoreTill.Client;

namespace StoreTill.Desktop;

public partial class MainWindow : Window
{
    public MainWindow(TillViewModel till, ThemeViewModel theme)
    {
        InitializeComponent();
        DataContext = till;
        ThemeButton.DataContext = theme;
    }

    // A scanner types into whatever has the focus, so it has to go back to the barcode box after each click.
    private void BackToBarcode(object sender, RoutedEventArgs e) => BarcodeBox.Focus();

    // A name stays in the box after Enter or Add. Selected, the next scan or typing replaces it.
    private void SelectName(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            BarcodeBox.SelectAll();
    }

    // The click comes before the command, so this waits for it.
    private void AddTyped(object sender, RoutedEventArgs e)
    {
        BarcodeBox.Focus();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, BarcodeBox.SelectAll);
    }

    // As many tiles in a row as fit.
    private void FitTiles(object sender, SizeChangedEventArgs e)
    {
        ((UniformGrid)sender).Columns = Math.Max(2, (int)(e.NewSize.Width / 140));
    }

    private void BackToWork(object sender, RoutedEventArgs e) => (Till.SignIn.SignedIn ? BarcodeBox : NumberBox).Focus();

    private TillViewModel Till => (TillViewModel)DataContext;

    private Control PadBox => PinBox.IsFocused ? PinBox : NumberBox;

    // Sent as typing, so the caret and the longest PIN work as they do with the keyboard.
    private void PadDigit(object sender, RoutedEventArgs e)
    {
        var box = PadBox;
        box.Focus();
        var digit = (string)((Button)sender).Content;
        box.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, box, digit))
        {
            RoutedEvent = TextCompositionManager.TextInputEvent
        });
    }

    private void PadBack(object sender, RoutedEventArgs e)
    {
        var box = PadBox;
        box.Focus();
        EditingCommands.Backspace.Execute(null, box);
    }

    private void PadClear(object sender, RoutedEventArgs e)
    {
        var box = PadBox;
        box.Focus();
        if (box == PinBox)
            PinBox.Clear();
        else
            NumberBox.Clear();
    }

    private void SignIn(object sender, RoutedEventArgs e)
    {
        Till.SignIn.SignInCommand.Execute(PinBox.Password);
        PinBox.Clear();
        if (!Till.SignIn.SignedIn)
        {
            NumberBox.Focus();
            return;
        }
        Tabs.SelectedItem = SellTab;
        Till.ShowTilesCommand.Execute(null);
        FocusLater(BarcodeBox);
    }

    private void SignOut(object sender, RoutedEventArgs e)
    {
        ManagerPinBox.Clear();
        FocusLater(NumberBox);
    }

    // A password box can't be bound to the view model.
    private void ManagerPinChanged(object sender, RoutedEventArgs e) => Till.Refunds.ManagerPin = ManagerPinBox.Password;

    // The click comes before the refund runs, so this waits until it has used the PIN.
    private void ClearManagerPin(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(DispatcherPriority.Input, ManagerPinBox.Clear);

    // The box can't take the focus until it is on the screen.
    private void FocusLater(Control box) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => box.Focus());

    private async void EnterCode(object sender, RoutedEventArgs e)
    {
        if (((App)Application.Current).Enrol())
            await Till.Sync.RunAsync();
    }

    private void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        // Lists inside the tabs raise this event too.
        if (e.OriginalSource != Tabs || DataContext is not TillViewModel till)
            return;
        ManagerPinBox.Clear();
        if (RefundTab.IsSelected)
            till.Refunds.LoadCommand.Execute(null);
        else if (CashTab.IsSelected)
            till.Cash.OpenCommand.Execute(null);
        else
        {
            till.ShowTilesCommand.Execute(null);
            FocusLater(BarcodeBox);
        }
    }
}
