namespace DevFest.Scheduling;

public static class ScheduleHorizon
{
    // Legacy defaults for archived scripts and calendars without periods.
    public const int Days = 3;
    public const int MinutesPerDay = 24 * 60;
    public const int Minutes = Days * MinutesPerDay;

    public static int FromResources(IReadOnlyList<Resource> resources) =>
        resources.SelectMany(resource => resource.Periods)
            .Select(period => period.End)
            .DefaultIfEmpty(Minutes)
            .Max();
}
