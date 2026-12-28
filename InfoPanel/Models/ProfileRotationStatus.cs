using CommunityToolkit.Mvvm.ComponentModel;

namespace InfoPanel.Models
{
    /// <summary>
    /// Live profile rotation status shown on a USB panel's card, e.g. "Next profile: Gaming in 0:42".
    /// Updated every second by <see cref="Services.ProfileRotationService"/>. It is a separate object,
    /// not a device property, so its updates don't trigger a settings save, and it is never saved.
    /// </summary>
    public partial class ProfileRotationStatus : ObservableObject
    {
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsVisible))]
        private string _text = string.Empty;

        public bool IsVisible => Text.Length > 0;
    }
}
