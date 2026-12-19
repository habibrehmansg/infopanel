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
        // One checkbox per profile.
        private readonly ObservableCollection<ProfileCheckBox> _profileCheckBoxes = [];
        private bool _isListeningToProfiles;

        public ProfileRotationSettings()
        {
            InitializeComponent();
            ProfileCheckBoxList.ItemsSource = _profileCheckBoxes;

            Loaded += (_, _) =>
            {
                if (!_isListeningToProfiles)
                {
                    ConfigModel.Instance.Profiles.CollectionChanged += Profiles_CollectionChanged;
                    _isListeningToProfiles = true;
                }
                RebuildProfileCheckBoxes();
            };
            Unloaded += (_, _) =>
            {
                if (_isListeningToProfiles)
                {
                    ConfigModel.Instance.Profiles.CollectionChanged -= Profiles_CollectionChanged;
                    _isListeningToProfiles = false;
                }
            };
            DataContextChanged += (_, _) => RebuildProfileCheckBoxes();
        }

        private IProfileRotationDevice? Device => DataContext as IProfileRotationDevice;

        private void Profiles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildProfileCheckBoxes();

        private void RebuildProfileCheckBoxes()
        {
            foreach (var checkBox in _profileCheckBoxes)
            {
                checkBox.PropertyChanged -= ProfileCheckBox_PropertyChanged;
            }
            _profileCheckBoxes.Clear();

            if (Device is { } device)
            {
                foreach (var profile in ConfigModel.Instance.GetProfilesCopy())
                {
                    var checkBox = new ProfileCheckBox(profile) { IsInRotation = device.RotationProfileGuids.Contains(profile.Guid) };
                    checkBox.PropertyChanged += ProfileCheckBox_PropertyChanged;
                    _profileCheckBoxes.Add(checkBox);
                }
            }

            UpdateSelectionHint();
        }

        private void ProfileCheckBox_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ProfileCheckBox.IsInRotation) || Device is not { } device)
            {
                return;
            }

            // Assign a new list (not mutate) so the device raises PropertyChanged and settings are saved.
            // This also drops profiles that were deleted since they were selected.
            device.RotationProfileGuids = _profileCheckBoxes.Where(c => c.IsInRotation).Select(c => c.Profile.Guid).ToList();

            UpdateSelectionHint();
        }

        /// <summary>Shows "Select at least two profiles." until two or more are ticked.</summary>
        private void UpdateSelectionHint()
        {
            SelectionHint.Visibility = _profileCheckBoxes.Count(c => c.IsInRotation) < 2 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>
    /// The data behind one profile's checkbox in <see cref="ProfileRotationSettings"/>.
    /// Top-level (not nested) so the XAML item template can name it in its DataType.
    /// </summary>
    public partial class ProfileCheckBox(Profile profile) : ObservableObject
    {
        public Profile Profile { get; } = profile;

        [ObservableProperty]
        private bool _isInRotation;
    }
}
