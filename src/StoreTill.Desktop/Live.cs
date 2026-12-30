using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace StoreTill.Desktop;

public static class Live
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(Live), new PropertyMetadata("", Changed));

    public static string GetText(TextBlock block) => (string)block.GetValue(TextProperty);

    public static void SetText(TextBlock block, string text) => block.SetValue(TextProperty, text);

    // WPF doesn't tell a screen reader by itself that a live region changed.
    private static void Changed(DependencyObject changed, DependencyPropertyChangedEventArgs e)
    {
        var block = (TextBlock)changed;
        block.Text = (string)e.NewValue;
        UIElementAutomationPeer.CreatePeerForElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
