using InfoPanel.Models;
using Serilog;
using Serilog.Events;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace InfoPanel.Services
{
    /// <summary>
    /// Switches each enabled USB panel to its next selected profile every N seconds,
    /// for devices that have profile rotation turned on.
    /// Runs on the UI dispatcher, like <see cref="GlobalHotkeyService"/>, because
    /// <c>ProfileGuid</c> is bound to the USB panels page.
    /// </summary>
    public sealed class ProfileRotationService
    {
        private static readonly ILogger Logger = Log.ForContext<ProfileRotationService>();

        public static ProfileRotationService Instance { get; } = new();

        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(1);

        // Same lower bound as the settings box. Each switch saves settings.xml, so keep switches a few seconds apart.
        private const int MinimumIntervalSeconds = 5;

        /// <summary>Why the rotation moved a device to another profile. Logged with each switch.</summary>
        private enum SwitchReason
        {
            /// <summary>Rotation just started while the device showed a profile outside the rotation.</summary>
            RotationStarted,

            /// <summary>The profile on screen was deleted.</summary>
            ProfileDeleted,

            /// <summary>The profile on screen has been up for the full interval.</summary>
            IntervalElapsed,
        }

        /// <summary>The countdown for the profile a device is showing.</summary>
        private sealed class DeviceRotationState
        {
            /// <summary>The profile the countdown is running for.</summary>
            public Guid CurrentProfileGuid;

            /// <summary><see cref="Environment.TickCount64"/> when the device started showing that profile.</summary>
            public long CurrentProfileSinceMs;

            /// <summary>
            /// False until the rotation has at least two profiles to rotate between.
            /// Reset when rotation is turned off, the device is disabled or InfoPanel restarts.
            /// </summary>
            public bool HasStarted;
        }

        // Keyed by device instance, so removed devices drop out on their own.
        private readonly ConditionalWeakTable<IProfileRotationDevice, DeviceRotationState> _rotationStates = new();

        // The profile list as it was at the last check, to find where a since-deleted profile used to be.
        private List<Guid> _profileGuidsAtLastCheck = [];

        private DispatcherTimer? _timer;

        // Set while an immediate check is queued, so several removals in a row trigger only one.
        private volatile bool _immediateCheckQueued;

        private ProfileRotationService() { }

        public void Start()
        {
            if (_timer != null) return;

            Application.Current.Dispatcher.Invoke(() =>
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background, Application.Current.Dispatcher)
                {
                    Interval = CheckInterval
                };
                _timer.Tick += Timer_Tick;
                _timer.Start();

                ConfigModel.Instance.Profiles.CollectionChanged += Profiles_CollectionChanged;
            });

            Logger.Information("ProfileRotationService started");
        }

        public void Stop()
        {
            if (_timer == null) return;

            try
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    ConfigModel.Instance.Profiles.CollectionChanged -= Profiles_CollectionChanged;

                    _timer?.Stop();
                    if (_timer != null) _timer.Tick -= Timer_Tick;
                    _timer = null;
                });
            }
            catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
            {
                Logger.Debug("Dispatcher shutdown during ProfileRotationService stop: {Message}", ex.Message);
            }

            Logger.Information("ProfileRotationService stopped");
        }

        private void Timer_Tick(object? sender, EventArgs e) => RotateDueDevices();

        /// <summary>
        /// A deleted profile leaves its panels black, so check right away instead of waiting for the next tick.
        /// </summary>
        private void Profiles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action is not (NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace) || _immediateCheckQueued)
            {
                return;
            }

            // Deferred so it runs after the removal (made under the profiles lock) has finished,
            // and on the UI thread even if the collection was changed elsewhere.
            _immediateCheckQueued = true;
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                _immediateCheckQueued = false;
                if (_timer != null)
                {
                    RotateDueDevices();
                }
            });
        }

        /// <summary>
        /// Moves every device whose interval has run out, whose profile was deleted, or whose rotation
        /// just started while it shows a profile outside the rotation, to its next profile.
        /// </summary>
        private void RotateDueDevices()
        {
            try
            {
                var nowMs = Environment.TickCount64;
                var existingProfiles = ConfigModel.Instance.GetProfilesCopy();
                var existingProfileGuids = existingProfiles.Select(p => p.Guid).ToList();

                foreach (var device in GetAllPanelDevices())
                {
                    if (!device.Enabled || !device.ProfileRotationEnabled)
                    {
                        // Re-enabling starts a fresh countdown.
                        _rotationStates.Remove(device);
                        continue;
                    }

                    if (!_rotationStates.TryGetValue(device, out var rotationState))
                    {
                        rotationState = new DeviceRotationState { CurrentProfileGuid = device.ProfileGuid, CurrentProfileSinceMs = nowMs };
                        _rotationStates.Add(device, rotationState);
                    }
                    else if (device.ProfileGuid != rotationState.CurrentProfileGuid)
                    {
                        // Switched by the user or a hotkey: give the new profile a full interval.
                        rotationState.CurrentProfileGuid = device.ProfileGuid;
                        rotationState.CurrentProfileSinceMs = nowMs;
                    }

                    // A deleted profile leaves the panel black, so move on now instead of waiting out the interval.
                    var currentProfileDeleted = !existingProfileGuids.Contains(device.ProfileGuid);
                    SwitchReason switchReason;

                    if (!rotationState.HasStarted)
                    {
                        // Wait until there is something to rotate between (the settings ask for two profiles).
                        var rotationProfileCount = existingProfiles.Count(p => device.RotationProfileGuids.Contains(p.Guid));
                        if (rotationProfileCount < 2)
                        {
                            continue;
                        }

                        rotationState.HasStarted = true;
                        rotationState.CurrentProfileSinceMs = nowMs;

                        // Showing a profile outside the rotation: switch to the rotation now
                        // rather than keeping that profile up for a full interval.
                        var currentProfileInRotation = !currentProfileDeleted && device.RotationProfileGuids.Contains(device.ProfileGuid);
                        if (currentProfileInRotation)
                        {
                            continue;
                        }

                        switchReason = currentProfileDeleted ? SwitchReason.ProfileDeleted : SwitchReason.RotationStarted;
                    }
                    else
                    {
                        var intervalElapsed = nowMs - rotationState.CurrentProfileSinceMs >= GetIntervalMs(device);
                        if (!currentProfileDeleted && !intervalElapsed)
                        {
                            continue;
                        }

                        switchReason = currentProfileDeleted ? SwitchReason.ProfileDeleted : SwitchReason.IntervalElapsed;
                    }

                    rotationState.CurrentProfileSinceMs = nowMs;

                    var nextProfile = GetNextProfile(device, existingProfiles, _profileGuidsAtLastCheck);
                    if (nextProfile == null)
                    {
                        continue;
                    }

                    device.ProfileGuid = nextProfile.Guid;
                    rotationState.CurrentProfileGuid = nextProfile.Guid;

                    // Timed switches happen every few seconds, so keep them out of the release log.
                    var logLevel = switchReason == SwitchReason.IntervalElapsed ? LogEventLevel.Debug : LogEventLevel.Information;
                    Logger.Write(logLevel, "Profile rotation: switched device {DeviceId} to profile {Profile} ({Reason})",
                        device.DeviceId, nextProfile.Name, switchReason);
                }

                UpdateRotationStatuses(existingProfiles, nowMs);

                _profileGuidsAtLastCheck = existingProfileGuids;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Profile rotation check failed");
            }
        }

        private static long GetIntervalMs(IProfileRotationDevice device) =>
            (long)Math.Max(MinimumIntervalSeconds, device.ProfileRotationIntervalSeconds) * 1000;

        /// <summary>Refreshes the countdown text on every device card.</summary>
        private void UpdateRotationStatuses(IReadOnlyList<Profile> existingProfiles, long nowMs)
        {
            foreach (var device in GetAllPanelDevices())
            {
                device.RotationStatus.Text = GetRotationStatusText(device, existingProfiles, nowMs);
            }
        }

        private string GetRotationStatusText(IProfileRotationDevice device, IReadOnlyList<Profile> existingProfiles, long nowMs)
        {
            if (!device.Enabled || !device.ProfileRotationEnabled)
            {
                return string.Empty;
            }

            if (!_rotationStates.TryGetValue(device, out var rotationState) || !rotationState.HasStarted)
            {
                return "Profile rotation: select at least two profiles";
            }

            var nextProfile = GetNextProfile(device, existingProfiles, _profileGuidsAtLastCheck);
            if (nextProfile == null)
            {
                return "Profile rotation: no other profile to switch to";
            }

            var remainingMs = Math.Max(0, GetIntervalMs(device) - (nowMs - rotationState.CurrentProfileSinceMs));
            var remaining = TimeSpan.FromSeconds(Math.Ceiling(remainingMs / 1000.0));
            return $"Next profile: {nextProfile.Name} in {(int)remaining.TotalMinutes}:{remaining.Seconds:D2}";
        }

        /// <summary>
        /// The first profile in the device's rotation that comes after the current one in the profile list,
        /// wrapping around to the start.
        /// If the current profile was just deleted, its place in <paramref name="profileGuidsAtLastCheck"/> is used,
        /// so the rotation carries on from where it was.
        /// Null when the rotation has no other profile to switch to.
        /// </summary>
        internal static Profile? GetNextProfile(IProfileRotationDevice device, IReadOnlyList<Profile> existingProfiles, IReadOnlyList<Guid> profileGuidsAtLastCheck)
        {
            var rotationGuids = device.RotationProfileGuids;
            var rotationProfiles = existingProfiles.Where(p => rotationGuids.Contains(p.Guid)).ToList();
            if (rotationProfiles.Count == 0)
            {
                return null;
            }

            IReadOnlyList<Guid> profileList = existingProfiles.Select(p => p.Guid).ToList();
            var currentIndex = IndexOf(profileList, device.ProfileGuid);
            if (currentIndex < 0)
            {
                profileList = profileGuidsAtLastCheck;
                currentIndex = IndexOf(profileList, device.ProfileGuid);
            }

            // Falls back to the first rotation profile when the current one can't be placed (e.g. right after startup).
            var nextProfile = currentIndex < 0
                ? rotationProfiles[0]
                : rotationProfiles.FirstOrDefault(profile => IndexOf(profileList, profile.Guid) > currentIndex) ?? rotationProfiles[0];

            return nextProfile.Guid == device.ProfileGuid ? null : nextProfile;
        }

        private static int IndexOf(IReadOnlyList<Guid> guids, Guid guid)
        {
            for (var i = 0; i < guids.Count; i++)
            {
                if (guids[i] == guid) return i;
            }

            return -1;
        }

        private static List<IProfileRotationDevice> GetAllPanelDevices()
        {
            var settings = ConfigModel.Instance.Settings;
            return [
                .. settings.BeadaPanelDevices,
                .. settings.TuringPanelDevices,
                .. settings.LianLiPanelDevices,
                .. settings.ThermalrightPanelDevices,
                .. settings.ThermaltakePanelDevices,
                .. settings.JlPanelDevices,
                .. settings.JonsboPanelDevices,
                .. settings.VmaxPanelDevices
            ];
        }
    }
}
