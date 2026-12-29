using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StoreTill.Core;

namespace StoreTill.Client;

/// <summary>Swaps a code from support for this till's key. If the till was enrolled before, the code has to be for the same till.</summary>
public partial class EnrolViewModel(HttpClient http, TillKey? before, ITillLog log) : ObservableObject
{
    [ObservableProperty] private string _code = "";
    [ObservableProperty] private string _message = "Ask support for a code.";
    [ObservableProperty] private TillKey? _key;

    [RelayCommand]
    private async Task EnrolAsync()
    {
        if (string.IsNullOrWhiteSpace(Code))
            return;
        try
        {
            var key = await HeadOffice.EnrolAsync(http, Code, before);
            if (key is null)
                Message = before is null
                    ? "That code is wrong, used or too old. Ask support for a new one."
                    : $"That code is wrong, used, too old or for another till. This is store {before.Store}, till {before.Till}.";
            else
                Key = key;
        }
        catch (Exception e) when (HeadOffice.IsNetworkProblem(e))
        {
            Message = "Head office can't be reached. Try again in a moment.";
        }
        catch (Exception e)
        {
            log.Write($"Could not set up the till: {e}");
            Message = "This till has a problem. Call support.";
        }
    }
}
