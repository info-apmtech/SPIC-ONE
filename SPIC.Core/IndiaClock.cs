using System;

namespace SPIC.Core
{
    /// <summary>
    /// The business date for reports. The server clock is UTC, which is still on
    /// yesterday between midnight and 05:30 in India.
    /// </summary>
    public static class IndiaClock
    {
        /// <summary>Today's date in India. Keeps the UTC kind the database queries expect.</summary>
        public static DateTime Today => DateTime.UtcNow.AddMinutes(330).Date;
    }
}
