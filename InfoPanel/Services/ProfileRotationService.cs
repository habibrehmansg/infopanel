using InfoPanel.Models;
using Serilog;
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
    /// Switches each enabled USB panel to its next selected profile every N minutes,
    /// for devices that have profile rotation turned on.
    /// Runs on the UI dispatcher, like <see cref="GlobalHotkeyService"/>, because
    /// <c>ProfileGuid</c> is bound to the USB panels page.
    /// </summary>
    public sealed class ProfileRotationService
    {
        private static readonly ILogger Logger = Log.ForContext<ProfileRotationService>();

        public static ProfileRotationService Instance { get; } = new();

        private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

        private sealed class RotationState
        {
            /// <summary>The profile the countdown is running for.</summary>
            public Guid ShownProfile;

            /// <summary><see cref="Environment.TickCount64"/> when that profile was first seen on the device.</summary>
            public long ShownSinceMs;
        }

        // Keyed by device instance, so removed devices drop out on their own.
        private readonly ConditionalWeakTable<IProfileRotationDevice, RotationState> _states = new();

        // Profile order seen on the previous tick, to place a profile that has since been deleted.
        private List<Guid> _previousProfileOrder = [];

        private DispatcherTimer? _timer;

        // Coalesces several removals in a row into one immediate check.
        private volatile bool _checkPending;

        private ProfileRotationService() { }

        public void Start()
        {
            if (_timer != null) return;

            Application.Current.Dispatcher.Invoke(() =>
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background, Application.Current.Dispatcher)
                {
                    Interval = TickInterval
                };
                _timer.Tick += OnTick;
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
                    if (_timer != null) _timer.Tick -= OnTick;
                    _timer = null;
                });
            }
            catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
            {
                Logger.Debug("Dispatcher shutdown during ProfileRotationService stop: {Message}", ex.Message);
            }

            Logger.Information("ProfileRotationService stopped");
        }

        private void OnTick(object? sender, EventArgs e) => CheckDevices();

        /// <summary>
        /// A deleted profile leaves its panels black, so check right away instead of waiting for the next tick.
        /// </summary>
        private void Profiles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action is not (NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace) || _checkPending)
            {
                return;
            }

            // Deferred so it runs after the removal (made under the profiles lock) has finished,
            // and on the UI thread even if the collection was changed elsewhere.
            _checkPending = true;
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                _checkPending = false;
                if (_timer != null)
                {
                    CheckDevices();
                }
            });
        }

        private void CheckDevices()
        {
            try
            {
                var nowMs = Environment.TickCount64;
                var profiles = ConfigModel.Instance.GetProfilesCopy();
                var profileOrder = profiles.Select(p => p.Guid).ToList();

                foreach (var device in GetDevices())
                {
                    if (!device.Enabled || !device.ProfileRotationEnabled)
                    {
                        // Re-enabling starts a fresh countdown.
                        _states.Remove(device);
                        continue;
                    }

                    if (!_states.TryGetValue(device, out var state))
                    {
                        state = new RotationState { ShownProfile = device.ProfileGuid, ShownSinceMs = nowMs };
                        _states.Add(device, state);
                    }
                    else if (device.ProfileGuid != state.ShownProfile)
                    {
                        // Switched by the user or a hotkey: give the new profile a full interval.
                        state.ShownProfile = device.ProfileGuid;
                        state.ShownSinceMs = nowMs;
                    }

                    // A deleted profile leaves the panel black, so move on now instead of waiting out the interval.
                    var profileMissing = !profileOrder.Contains(device.ProfileGuid);
                    var intervalMs = (long)Math.Max(1, device.ProfileRotationIntervalMinutes) * 60_000;
                    if (!profileMissing && nowMs - state.ShownSinceMs < intervalMs)
                    {
                        continue;
                    }

                    state.ShownSinceMs = nowMs;

                    var next = GetNextProfile(device, profiles, _previousProfileOrder);
                    if (next == null)
                    {
                        continue;
                    }

                    device.ProfileGuid = next.Guid;
                    state.ShownProfile = next.Guid;

                    Logger.Information("Profile rotation: switched device {DeviceId} to profile {Profile}{Reason}",
                        device.DeviceId, next.Name, profileMissing ? " (previous profile no longer exists)" : string.Empty);
                }

                _previousProfileOrder = profileOrder;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Profile rotation tick failed");
            }
        }

        /// <summary>
        /// The first selected profile after the current one, in profile-list order, wrapping around.
        /// If the current profile was just deleted, its place in <paramref name="previousOrder"/> is used,
        /// so the rotation carries on from where it was.
        /// Null when no other profile is selected.
        /// </summary>
        internal static Profile? GetNextProfile(IProfileRotationDevice device, IReadOnlyList<Profile> profiles, IReadOnlyList<Guid> previousOrder)
        {
            var selected = device.ProfileRotationGuids;
            var candidates = profiles.Where(p => selected.Contains(p.Guid)).ToList();
            if (candidates.Count == 0)
            {
                return null;
            }

            IReadOnlyList<Guid> order = profiles.Select(p => p.Guid).ToList();
            var currentPosition = IndexOf(order, device.ProfileGuid);
            if (currentPosition < 0)
            {
                order = previousOrder;
                currentPosition = IndexOf(order, device.ProfileGuid);
            }

            // Falls back to the first selected profile when the current one can't be placed (e.g. right after startup).
            var next = currentPosition < 0
                ? candidates[0]
                : candidates.FirstOrDefault(c => IndexOf(order, c.Guid) > currentPosition) ?? candidates[0];

            return next.Guid == device.ProfileGuid ? null : next;
        }

        private static int IndexOf(IReadOnlyList<Guid> order, Guid guid)
        {
            for (var i = 0; i < order.Count; i++)
            {
                if (order[i] == guid) return i;
            }

            return -1;
        }

        private static List<IProfileRotationDevice> GetDevices()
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
