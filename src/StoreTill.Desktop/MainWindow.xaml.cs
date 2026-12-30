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
        // The list is filled again first, so this waits for it to be laid out.
        till.Added += line => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => BasketList.ScrollIntoView(line));
    }

    // A scanner types into whatever has the focus.
    private void BackToBarcode(object sender, RoutedEventArgs e) => BarcodeBox.Focus();

    private void SelectName(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            BarcodeBox.SelectAll();
    }

    // The click comes before the command.
    private void AddTyped(object sender, RoutedEventArgs e)
    {
        BarcodeBox.Focus();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, BarcodeBox.SelectAll);
    }

    private void FitTiles(object sender, SizeChangedEventArgs e)
    {
        ((UniformGrid)sender).Columns = Math.Max(2, (int)(e.NewSize.Width / 140));
    }

    private void BackToWork(object sender, RoutedEventArgs e) => (Till.SignIn.SignedIn ? BarcodeBox : NumberBox).Focus();

    private TillViewModel Till => (TillViewModel)DataContext;

    private Control PadBox => PinBox.IsFocused ? PinBox : NumberBox;

    // Sent as typing, so the caret and max length work.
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

    // A PasswordBox can't be bound.
    private void ManagerPinChanged(object sender, RoutedEventArgs e) => Till.Refunds.ManagerPin = ManagerPinBox.Password;

    // Cleared after the refund has read it.
    private void ClearManagerPin(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(DispatcherPriority.Input, ManagerPinBox.Clear);

    // It can't take focus until it is shown.
    private void FocusLater(Control box) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => box.Focus());

    private async void EnterCode(object sender, RoutedEventArgs e)
    {
        var enrolled = ((App)Application.Current).Enrol();
        BackToWork(sender, e);
        if (enrolled)
            await Till.Sync.RunAsync();
    }

    private void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        // Lists inside the tabs raise this too.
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
