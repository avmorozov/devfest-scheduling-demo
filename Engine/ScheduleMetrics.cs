namespace DevFest.Scheduling.Engine;

public sealed record IdlePeriod(int Start, int End);

internal static class ScheduleMetrics
{
    public static (IReadOnlyList<IdlePeriod> Periods, double? Utilization) ResourceUsage(
        IReadOnlyList<Resource> resources, IReadOnlyList<Operation> operations, string kind)
    {
        var matchingResources = resources.Where(resource => resource.Kind == kind).ToArray();
        if (matchingResources.Length == 0)
            return ([], null);

        var resourceIds = matchingResources.Select(resource => resource.Id).ToHashSet();
        var availableChanges = new long[ScheduleHorizon.Minutes + 1];
        var activeChanges = new int[ScheduleHorizon.Minutes + 1];
        foreach (var period in matchingResources.SelectMany(resource => resource.Periods).Where(period => period.Capacity > 0))
        {
            availableChanges[period.Start] += period.Capacity;
            availableChanges[period.End] -= period.Capacity;
        }
        foreach (var operation in operations.Where(operation => resourceIds.Contains(operation.Resource)))
        {
            activeChanges[operation.Start]++;
            activeChanges[operation.End]--;
        }

        long available = 0;
        var active = 0;
        var idlePeriods = new List<IdlePeriod>();
        var pendingGaps = new List<IdlePeriod>();
        int? gapStart = null;
        long gapCapacity = 0;
        long totalCapacity = 0;
        long usedCapacity = 0;
        var workedToday = false;
        for (var minute = 0; minute < ScheduleHorizon.Minutes; minute++)
        {
            if (minute % ScheduleHorizon.MinutesPerDay == 0)
            {
                workedToday = false;
                gapStart = null;
                pendingGaps.Clear();
                gapCapacity = 0;
            }

            available += availableChanges[minute];
            active += activeChanges[minute];
            if (active > 0)
            {
                // Count a gap only when another operation starts on the same day.
                CloseGap(minute);
                idlePeriods.AddRange(pendingGaps);
                pendingGaps.Clear();
                totalCapacity += gapCapacity + available;
                usedCapacity += Math.Min(available, active);
                gapCapacity = 0;
                workedToday = true;
            }
            else if (workedToday && available > 0)
            {
                gapStart ??= minute;
                gapCapacity += available;
            }
            else
            {
                CloseGap(minute);
            }
        }

        return (idlePeriods, totalCapacity > 0 ? (double)usedCapacity / totalCapacity : null);

        void CloseGap(int minute)
        {
            if (gapStart is { } start)
            {
                pendingGaps.Add(new(start, minute));
                gapStart = null;
            }
        }
    }
}
