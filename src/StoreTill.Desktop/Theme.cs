using System.Windows;

namespace StoreTill.Desktop;

/// <summary>Loads the colours. The styles look them up by name, so changing this redraws everything.</summary>
public static class Theme
{
    public static void Apply(Application app, bool dark)
    {
        var name = SystemParameters.HighContrast ? "Contrast" : dark ? "Dark" : "Light";
        app.Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/StoreTill.Desktop;component/Look/{name}.xaml", UriKind.Relative)
        };
    }
}
