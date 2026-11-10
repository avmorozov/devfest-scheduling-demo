namespace DevFest.Scheduling;

public sealed record Operation(
    string Id,
    string Order,
    int Step,
    string Name,
    string Resource,
    int Start,
    int Duration,
    IReadOnlyList<string>? Predecessors = null,
    IReadOnlyList<string>? AllowedResources = null)
{
    public int End => Start + Duration;
}
