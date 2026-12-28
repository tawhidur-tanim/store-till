using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using StoreTill.Core;

namespace StoreTill.Client;

/// <summary>Who is using the till.</summary>
public partial class SignInViewModel(StaffCheck check) : ObservableObject
{
    [ObservableProperty] private string _number = "";
    [ObservableProperty] private string _message = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SignedIn), nameof(SignedOut))]
    private StaffMember? _user;

    public bool SignedIn => User is not null;
    public bool SignedOut => User is null;

    [RelayCommand]
    private void SignIn(string pin)
    {
        (User, Message) = check.Check(Number, pin);
        Number = "";
    }
}
