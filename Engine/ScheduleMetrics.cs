namespace DevFest.Scheduling.Engine;

internal static class ScheduleMetrics
{
    public static int BurnerIdleMinutes(ScheduleSnapshot plan)
    {
        var burners = plan.Resources.Where(resource => resource.Kind == "burner").ToArray();
        if (burners.Length == 0)
            return 0;

        var burnerIds = burners.Select(resource => resource.Id).ToHashSet();
        var availableChanges = new int[ScheduleHorizon.Minutes + 1];
        var activeChanges = new int[ScheduleHorizon.Minutes + 1];
        foreach (var period in burners.SelectMany(resource => resource.Periods).Where(period => period.Capacity > 0))
        {
            availableChanges[period.Start]++;
            availableChanges[period.End]--;
        }
        foreach (var operation in plan.Operations.Where(operation => burnerIds.Contains(operation.Resource)))
        {
            activeChanges[operation.Start]++;
            activeChanges[operation.End]--;
        }

        var available = 0;
        var active = 0;
        var idleMinutes = 0;
        var gap = 0;
        var workedToday = false;
        for (var minute = 0; minute < ScheduleHorizon.Minutes; minute++)
        {
            if (minute % ScheduleHorizon.MinutesPerDay == 0)
            {
                workedToday = false;
                gap = 0;
            }

            available += availableChanges[minute];
            active += activeChanges[minute];
            if (active > 0)
            {
                // Count a gap only when another operation starts on the same day.
                idleMinutes += gap;
                gap = 0;
                workedToday = true;
            }
            else if (workedToday && available > 0)
            {
                gap++;
            }
        }

        return idleMinutes;
    }
}
