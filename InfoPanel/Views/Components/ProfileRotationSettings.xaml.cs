using CommunityToolkit.Mvvm.ComponentModel;
using InfoPanel.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace InfoPanel.Views.Components
{
    /// <summary>
    /// Per-device "rotate profiles every N minutes" settings, shown in each USB panel's Advanced popup.
    /// Its DataContext is the device, which must implement <see cref="IProfileRotationDevice"/>.
    /// </summary>
    public partial class ProfileRotationSettings : UserControl
    {
        private readonly ObservableCollection<ProfileOption> _options = [];
        private bool _isSubscribed;

        public ProfileRotationSettings()
        {
            InitializeComponent();
            ProfileOptionsList.ItemsSource = _options;

            Loaded += (_, _) =>
            {
                if (!_isSubscribed)
                {
                    ConfigModel.Instance.Profiles.CollectionChanged += Profiles_CollectionChanged;
                    _isSubscribed = true;
                }
                RebuildOptions();
            };
            Unloaded += (_, _) =>
            {
                if (_isSubscribed)
                {
                    ConfigModel.Instance.Profiles.CollectionChanged -= Profiles_CollectionChanged;
                    _isSubscribed = false;
                }
            };
            DataContextChanged += (_, _) => RebuildOptions();
        }

        private IProfileRotationDevice? Device => DataContext as IProfileRotationDevice;

        private void Profiles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildOptions();

        private void RebuildOptions()
        {
            foreach (var option in _options)
            {
                option.PropertyChanged -= Option_PropertyChanged;
            }
            _options.Clear();

            if (Device is { } device)
            {
                foreach (var profile in ConfigModel.Instance.GetProfilesCopy())
                {
                    var option = new ProfileOption(profile) { IsSelected = device.ProfileRotationGuids.Contains(profile.Guid) };
                    option.PropertyChanged += Option_PropertyChanged;
                    _options.Add(option);
                }
            }

            UpdateHint();
        }

        private void Option_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ProfileOption.IsSelected) || Device is not { } device)
            {
                return;
            }

            // Assign a new list (not mutate) so the device raises PropertyChanged and settings are saved.
            // This also drops profiles that were deleted since they were selected.
            device.ProfileRotationGuids = _options.Where(o => o.IsSelected).Select(o => o.Profile.Guid).ToList();

            UpdateHint();
        }

        private void UpdateHint()
        {
            SelectionHint.Visibility = _options.Count(o => o.IsSelected) < 2 ? Visibility.Visible : Visibility.Collapsed;
        }

        public partial class ProfileOption(Profile profile) : ObservableObject
        {
            public Profile Profile { get; } = profile;

            [ObservableProperty]
            private bool _isSelected;
        }
    }
}
