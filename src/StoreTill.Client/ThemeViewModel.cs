using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace StoreTill.Client;

public partial class ThemeViewModel(string file) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Other))]
    private bool _dark = Saved(file);

    public string Other => Dark ? "Light" : "Dark";

    [RelayCommand]
    private void Toggle()
    {
        Dark = !Dark;
        try
        {
            File.WriteAllText(file, Dark ? "dark" : "light");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not remembered, but that's all.
        }
    }

    private static bool Saved(string file)
    {
        try
        {
            return File.ReadAllText(file) == "dark";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
