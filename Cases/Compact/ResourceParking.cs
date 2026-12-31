#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

// Готовим поминутные календари свободной мощности ресурсов.
internal sealed class ResourceParking(IReadOnlyList<Resource> resources)
{
    private readonly Dictionary<string, int[]> remaining = resources.ToDictionary(resource => resource.Id, BuildCapacity);

    // Выбираем самое раннее свободное окно и занимаем место на ресурсе.
    public (string Resource, int Start) Park(IReadOnlyList<string> candidates, int earliest, int duration, string operation)
    {
        if (duration < 1)
            throw new InvalidOperationException("Длительность операции должна быть положительной.");
        if (candidates.Count == 0)
            throw new InvalidOperationException($"Для операции «{operation}» нет подходящих ресурсов.");

        string? resource = null;
        var start = -1;
        foreach (var resourceId in candidates)
        {
            if (!remaining.TryGetValue(resourceId, out var capacity))
                throw new InvalidOperationException($"Для операции «{operation}» указан неизвестный ресурс «{resourceId}».");

            var slot = FindSlot(capacity, earliest, duration);
            if (slot < 0 || (start >= 0 && slot >= start))
                continue;

            resource = resourceId;
            start = slot;
        }

        if (resource is null)
            throw new InvalidOperationException($"Для операции «{operation}» нет свободного места в календаре ресурса.");

        Reserve(resource, start, start + duration);
        return (resource, start);
    }

    // Занимаем одно место на ресурсе на весь указанный интервал.
    public void Reserve(string resource, int start, int end)
    {
        var capacity = remaining[resource];
        for (var minute = start; minute < end; minute++)
            capacity[minute]--;
    }

    // Раскладываем календарь ресурса по минутам, чтобы отслеживать свободные места.
    private static int[] BuildCapacity(Resource resource)
    {
        var capacity = new int[resource.Periods.Select(period => period.End).DefaultIfEmpty().Max()];
        foreach (var period in resource.Periods)
            Array.Fill(capacity, period.Capacity, period.Start, period.End - period.Start);
        return capacity;
    }

    // Ищем непрерывный интервал, где на каждой минуте есть хотя бы одно место.
    private static int FindSlot(int[] capacity, int earliest, int duration)
    {
        var consecutive = 0;
        for (var minute = earliest; minute < capacity.Length; minute++)
        {
            consecutive = capacity[minute] > 0 ? consecutive + 1 : 0;
            if (consecutive == duration)
                return minute + 1 - duration;
        }

        return -1;
    }
}
