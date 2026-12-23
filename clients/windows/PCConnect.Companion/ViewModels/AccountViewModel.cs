using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Core.Contracts;

namespace PCConnect.Companion.ViewModels;

public partial class AccountViewModel(
    PcConnectClient api,
    ILogger<AccountViewModel> logger,
    ReminderOfflineStore? offlineStore = null) : ObservableObject
{
    [ObservableProperty]
    private string _firstName = string.Empty;

    [ObservableProperty]
    private string _lastName = string.Empty;

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private string _email = string.Empty;

    [ObservableProperty]
    private string _timezone = string.Empty;

    [ObservableProperty]
    private bool _isEmailVerified;

    /// <summary>The two letters in the sidebar's avatar.</summary>
    public string Initials
    {
        get
        {
            var source = string.IsNullOrWhiteSpace(DisplayName) ? Email : DisplayName;

            var letters = source
                .Split([' ', '.', '_', '-', '@'], StringSplitOptions.RemoveEmptyEntries)
                .Take(2)
                .Select(part => char.ToUpperInvariant(part[0]));

            var initials = string.Concat(letters);
            return initials.Length == 0 ? "?" : initials;
        }
    }

    public async Task LoadAsync()
    {
        if (string.IsNullOrEmpty(Email) && offlineStore?.GetProfile() is { } cached)
        {
            Apply(cached);
        }

        try
        {
            if (await api.GetProfileAsync() is { } profile)
            {
                offlineStore?.SaveProfile(profile);
                Apply(profile);
            }
        }
        catch (Exception ex) when (ex is PcConnectApiException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Profile load failed");
        }
    }

    private void Apply(ProfileResponse profile)
    {
        FirstName = profile.FirstName;
        LastName = profile.LastName;
        var fullName = $"{profile.FirstName} {profile.LastName}".Trim();
        DisplayName = fullName.Length > 0 ? fullName : profile.Email;
        OnPropertyChanged(nameof(Initials));
        Email = profile.Email;
        Timezone = profile.Timezone;
        IsEmailVerified = profile.IsEmailVerified;
    }

}
