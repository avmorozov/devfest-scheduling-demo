namespace DevFest.Scheduling;

public sealed record Operation(
    string Id,
    string Order,
    int Step,
    string Name,
    string Resource,
    int Start,
    int Duration,
    IReadOnlyList<string>? Predecessors = null)
{
    public int End => Start + Duration;
}
