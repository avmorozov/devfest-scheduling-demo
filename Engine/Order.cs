namespace DevFest.Scheduling;

public sealed record Order(string Id, int Portions, int Priority, DateTime? Deadline = null);
