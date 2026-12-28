using System.Windows;
using StoreTill.Client;

namespace StoreTill.Desktop;

public partial class EnrolWindow : Window
{
    public EnrolWindow(EnrolViewModel enrol)
    {
        InitializeComponent();
        DataContext = enrol;
        // Closing now would lose the key that is on its way.
        Closing += (_, e) => e.Cancel = enrol.EnrolCommand.IsRunning && enrol.Key is null;
        enrol.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EnrolViewModel.Key))
                DialogResult = true;
        };
    }
}
