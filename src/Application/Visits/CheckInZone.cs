using System.Globalization;

namespace AxilRep.Application.Visits;

public enum ZoneOutcome { Within, TooFar, UnknownPlace, WeakGps }

/// <summary>
/// Decides whether a GPS check-in (medical rep visit or delivery) counts as inside the zone. It does not when the place has no saved position (it cannot be
/// measured), when the rep is farther than the zone radius, or when the phone sent no accuracy or one worse than the company limit `gps.max_accuracy_m`
/// (the position could be anywhere inside that circle). Anything but <see cref="ZoneOutcome.Within"/> needs a reason and is flagged for the supervisor.
/// </summary>
public static class CheckInZone
{
    public const string MaxAccuracySetting = "gps.max_accuracy_m";
    public const decimal DefaultMaxAccuracyM = 100m;

    public static ZoneOutcome Judge(decimal? distanceM, decimal radiusM, decimal? accuracyM, decimal maxAccuracyM)
    {
        if (distanceM is null) return ZoneOutcome.UnknownPlace;
        if (distanceM > radiusM) return ZoneOutcome.TooFar;
        if (accuracyM is null || accuracyM > maxAccuracyM) return ZoneOutcome.WeakGps;
        return ZoneOutcome.Within;
    }

    /// <summary>What the rep is told when a check-in outside the zone comes without a reason. <paramref name="place"/> is "the doctor's clinic", "the pharmacy" and so on.</summary>
    public static string NeedsReason(ZoneOutcome outcome, string place, decimal? distanceM, decimal radiusM, decimal? accuracyM, decimal maxAccuracyM) => outcome switch
    {
        ZoneOutcome.UnknownPlace => $"{Cap(place)} has no saved position. Write a reason to check in.",
        ZoneOutcome.TooFar => F($"You are {distanceM:0} m from {place} (the zone is {radiusM:0} m). Write a reason to check in."),
        ZoneOutcome.WeakGps => accuracyM is null
            ? "Your phone did not report how accurate its GPS is. Write a reason to check in, or try again with location turned on."
            : F($"Your GPS is only accurate to {accuracyM:0} m (the limit is {maxAccuracyM:0} m). Move to open sky and try again, or write a reason to check in."),
        _ => ""
    };

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
    private static string F(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
