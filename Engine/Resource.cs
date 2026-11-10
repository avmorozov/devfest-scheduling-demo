namespace DevFest.Scheduling;

public sealed record Resource(string Id, string Name, IReadOnlyList<CapacityPeriod> Periods, string? Kind = null);

public sealed record CapacityPeriod(int Start, int End, int Capacity);
