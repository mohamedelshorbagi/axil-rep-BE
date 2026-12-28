namespace AxilRep.Infrastructure.Persistence;

/// <summary>The day a visit counts on, for <c>visit v LEFT JOIN plan_item i</c>: a manager's visit marked done belongs to the day it was planned.</summary>
public static class VisitDays
{
    public static readonly string Counted =
        $"(CASE WHEN v.check_in_method = 'manual' AND i.day IS NOT NULL THEN i.day ELSE {LocalTime.Day("coalesce(v.device_time, v.created_at)")} END)";
}
