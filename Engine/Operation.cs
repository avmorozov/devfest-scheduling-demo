namespace DevFest.Scheduling;

public sealed record Operation(
    string Id,
    string Order,
    int Step,
    string Name,
    string Resource,
    int Start,
    int Duration)
{
    public int End => Start + Duration;
}
