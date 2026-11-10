namespace DevFest.Scheduling.Components;

public sealed record TimelineMove(long Revision, string Id, string Resource, int Start, int Duration);
