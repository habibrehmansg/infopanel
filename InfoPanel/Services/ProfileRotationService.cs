using InfoPanel.Models;
using Serilog;
using System;
using System.Collections.Generic;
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

        private DispatcherTimer? _timer;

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

        private void OnTick(object? sender, EventArgs e)
        {
            try
            {
                var nowMs = Environment.TickCount64;
                List<Profile>? profiles = null;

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
                        _states.Add(device, new RotationState { ShownProfile = device.ProfileGuid, ShownSinceMs = nowMs });
                        continue;
                    }

                    if (device.ProfileGuid != state.ShownProfile)
                    {
                        // Switched by the user or a hotkey: give the new profile a full interval.
                        state.ShownProfile = device.ProfileGuid;
                        state.ShownSinceMs = nowMs;
                        continue;
                    }

                    var intervalMs = (long)Math.Max(1, device.ProfileRotationIntervalMinutes) * 60_000;
                    if (nowMs - state.ShownSinceMs < intervalMs)
                    {
                        continue;
                    }

                    state.ShownSinceMs = nowMs;

                    profiles ??= ConfigModel.Instance.GetProfilesCopy();
                    var next = GetNextProfile(device, profiles);
                    if (next == null)
                    {
                        continue;
                    }

                    device.ProfileGuid = next.Guid;
                    state.ShownProfile = next.Guid;

                    Logger.Information("Profile rotation: switched device {DeviceId} to profile {Profile}",
                        device.DeviceId, next.Name);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Profile rotation tick failed");
            }
        }

        /// <summary>
        /// The selected profile after the current one, in profile-list order, wrapping around.
        /// Null when nothing else is selected.
        /// </summary>
        internal static Profile? GetNextProfile(IProfileRotationDevice device, IReadOnlyList<Profile> profiles)
        {
            var selected = device.ProfileRotationGuids;
            var candidates = profiles.Where(p => selected.Contains(p.Guid)).ToList();
            if (candidates.Count == 0)
            {
                return null;
            }

            // -1 when the current profile is not in the rotation, which starts it at the first one.
            var currentIndex = candidates.FindIndex(p => p.Guid == device.ProfileGuid);
            var next = candidates[(currentIndex + 1) % candidates.Count];

            return next.Guid == device.ProfileGuid ? null : next;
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
