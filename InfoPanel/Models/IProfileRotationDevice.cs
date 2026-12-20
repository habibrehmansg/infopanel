using System;
using System.Collections.Generic;

namespace InfoPanel.Models
{
    /// <summary>
    /// A USB panel device that can rotate through a set of profiles on a timer.
    /// Implemented by every *PanelDevice model; driven by <see cref="Services.ProfileRotationService"/>.
    /// </summary>
    public interface IProfileRotationDevice
    {
        string DeviceId { get; }

        bool Enabled { get; }

        /// <summary>The profile currently rendered on the device.</summary>
        Guid ProfileGuid { get; set; }

        bool ProfileRotationEnabled { get; set; }

        /// <summary>How many seconds each profile stays on screen before switching to the next one.</summary>
        int ProfileRotationIntervalSeconds { get; set; }

        /// <summary>
        /// Profiles to rotate between. They are shown in the order of the profile list.
        /// Replace the list (rather than mutating it) so the change is persisted.
        /// </summary>
        List<Guid> RotationProfileGuids { get; set; }

        /// <summary>Countdown text shown on the device card. Not saved.</summary>
        ProfileRotationStatus RotationStatus { get; }
    }
}
