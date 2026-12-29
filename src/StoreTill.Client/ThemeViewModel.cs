using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace StoreTill.Client;

/// <summary>Light or dark, remembered in a small file on this till.</summary>
public partial class ThemeViewModel(string file) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Other))]
    private bool _dark = Saved(file);

    /// <summary>What the button offers.</summary>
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
            // It still changes now. It just won't be remembered.
        }
    }

    // A file that can't be read is no reason for the till not to start.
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
