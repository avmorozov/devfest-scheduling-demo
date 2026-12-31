using DevFest.Scheduling;

internal static class IdleTime
{
    private const int Day = 24 * 60;

    // Эквивалент показателя Ганта для допустимого плана, без прохода по всем минутам календаря.
    public static long Measure(IReadOnlyList<Operation> plan, IReadOnlyList<Resource> resources, out long capacityMinutes)
    {
        var assigned = plan.ToLookup(operation => operation.Resource);
        long busy = 0;
        capacityMinutes = 0;
        foreach (var resource in resources)
        {
            var jobs = assigned[resource.Id].ToArray();
            if (jobs.Length == 0)
                continue;

            var firstDay = jobs.Min(operation => operation.Start) / Day;
            var lastDay = (jobs.Max(operation => operation.End) - 1) / Day;
            for (var day = firstDay; day <= lastDay; day++)
            {
                var start = day * Day;
                var end = start + Day;
                var firstStart = end;
                var lastEnd = start;
                foreach (var operation in jobs)
                {
                    if (operation.Start >= end || operation.End <= start)
                        continue;
                    var startInDay = Math.Max(start, operation.Start);
                    var endInDay = Math.Min(end, operation.End);
                    firstStart = Math.Min(firstStart, startInDay);
                    lastEnd = Math.Max(lastEnd, endInDay);
                    busy += endInDay - startInDay;
                }
                if (lastEnd <= firstStart)
                    continue;
                foreach (var period in resource.Periods)
                {
                    var overlap = Math.Min(lastEnd, period.End) - Math.Max(firstStart, period.Start);
                    capacityMinutes += (long)period.Capacity * Math.Max(0, overlap);
                }
            }
        }
        return capacityMinutes - busy;
    }
}
