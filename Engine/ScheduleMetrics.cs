namespace DevFest.Scheduling.Engine;

public sealed record IdlePeriod(int Start, int End, long Free, long Capacity);

internal sealed record ResourceUsage(
    IReadOnlyList<IdlePeriod> Periods, long IdleCapacityMinutes, int FullyIdleMinutes, double? Utilization);

internal static class ScheduleMetrics
{
    public static ResourceUsage Measure(
        IReadOnlyList<Resource> resources, IReadOnlyList<Operation> operations, string kind)
    {
        var matchingResources = resources.Where(resource => resource.Kind == kind).ToArray();
        if (matchingResources.Length == 0)
            return new([], 0, 0, null);

        var resourceIds = matchingResources.Select(resource => resource.Id).ToHashSet();
        var capacity = new long[ScheduleHorizon.Minutes + 1];
        var demand = new int[ScheduleHorizon.Minutes + 1];
        foreach (var period in matchingResources.SelectMany(resource => resource.Periods))
        {
            capacity[period.Start] += period.Capacity;
            capacity[period.End] -= period.Capacity;
        }
        foreach (var operation in operations.Where(operation => resourceIds.Contains(operation.Resource)))
        {
            demand[operation.Start]++;
            demand[operation.End]--;
        }

        for (var minute = 1; minute < ScheduleHorizon.Minutes; minute++)
        {
            capacity[minute] += capacity[minute - 1];
            demand[minute] += demand[minute - 1];
        }

        var periods = new List<IdlePeriod>();
        long idleCapacity = 0;
        long totalCapacity = 0;
        var fullyIdleMinutes = 0;
        for (var day = 0; day < ScheduleHorizon.Days; day++)
        {
            var start = day * ScheduleHorizon.MinutesPerDay;
            var end = start + ScheduleHorizon.MinutesPerDay;
            while (start < end && demand[start] == 0)
                start++;
            while (start < end && demand[end - 1] == 0)
                end--;

            for (var minute = start; minute < end;)
            {
                var available = capacity[minute];
                var free = Math.Max(0, available - demand[minute]);
                var next = minute + 1;
                while (next < end && capacity[next] == available
                       && Math.Max(0, available - demand[next]) == free)
                    next++;

                var duration = next - minute;
                totalCapacity += available * duration;
                idleCapacity += free * duration;
                if (free > 0)
                {
                    periods.Add(new(minute, next, free, available));
                    if (free == available)
                        fullyIdleMinutes += duration;
                }

                minute = next;
            }
        }

        return new(periods, idleCapacity, fullyIdleMinutes,
            totalCapacity > 0 ? (double)(totalCapacity - idleCapacity) / totalCapacity : null);
    }
}
