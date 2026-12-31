#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

internal sealed record ParkingOption(ResourcePlace Place, int PlaceIndex, int QueueIndex, int Start);

internal readonly record struct PlacementContext(int? GapBefore, int? GapAfter, int BusySpanMinutes, int IdleDelta,
    bool OpensDay, bool CreatesIsland, bool ChronologicalFirstUse);

internal sealed class ResourceParking
{
    private readonly Dictionary<string, ResourcePlace[]> byResource;

    // Готовим свободные места и окна по календарю каждого ресурса.
    public ResourceParking(IReadOnlyList<Resource> resources, int operationCount)
        : this(resources.ToDictionary(resource => resource.Id, resource => BuildPlaces(resource, operationCount))) { }

    // Создаём парковку из готовых очередей мест.
    private ResourceParking(Dictionary<string, ResourcePlace[]> byResource) => this.byResource = byResource;

    public IEnumerable<ResourcePlace> Places => byResource.Values.SelectMany(places => places);

    // Смотрим первое свободное окно, не меняя очередь, пока модель выбирает действие.
    public ParkingOption? Find(Operation draft, int earliest, IReadOnlyDictionary<string, Operation> scheduled,
        int requiredOpenMinutes = 0)
    {
        ParkingOption? selected = null;
        foreach (var resource in draft.AllowedResources ?? [])
        {
            var places = byResource[resource];
            for (var index = 0; index < places.Length; index++)
            {
                var place = places[index];
                var from = earliest;
                var first = FirstEndingAfter(place.Queue, earliest, scheduled);
                for (var position = first; position <= place.Queue.Count; position++)
                {
                    var next = position < place.Queue.Count ? scheduled[place.Queue[position]] : null;
                    var until = next?.Start ?? int.MaxValue;
                    var window = requiredOpenMinutes > draft.Duration
                        ? place.FindStart(from, requiredOpenMinutes) : place.FindStart(from, draft.Duration, until);
                    if (window >= 0 && draft.Duration <= until - window)
                    {
                        if (selected is null || window < selected.Start)
                            selected = new(place, index, position, window);
                        if (window == earliest)
                            return selected;
                        break;
                    }
                    if (next is not null)
                        from = Math.Max(from, next.End);
                }
            }
        }

        return selected;
    }

    // После ручного переноса распределяем очередь ресурса по местам, сохраняя её последовательность на каждом месте.
    public void ReadQueues(IReadOnlyList<Operation> plan)
    {
        var tails = new Dictionary<ResourcePlace, int>();
        foreach (var operation in plan.OrderBy(item => item.Start))
        {
            var places = byResource[operation.Resource];
            var place = places.FirstOrDefault(item => tails.GetValueOrDefault(item) <= operation.Start
                && item.FindStart(operation.Start, operation.Duration) == operation.Start);
            var start = operation.Start;
            if (place is null)
            {
                // Перенос может создать временное перекрытие. Выбираем место с ближайшим подходящим окном в хвосте.
                var window = places.Select(item => (Place: item, Start: item.FindStart(tails.GetValueOrDefault(item), operation.Duration)))
                    .Where(item => item.Start >= 0).OrderBy(item => item.Start).FirstOrDefault();
                place = window.Place;
                start = window.Start;
            }
            if (place is null)
                throw new InvalidOperationException($"Для операции «{operation.Name}» нет места в очереди ресурса.");
            place.Queue.Add(operation.Id);
            tails[place] = start + operation.Duration;
        }
    }

    // Возвращаем назначенное место по ресурсу и номеру его очереди.
    public ResourcePlace Place(string resource, int index) => byResource[resource][index];

    // Двоичным поиском находим первую операцию, чьё окончание позже заданной минуты.
    private static int FirstEndingAfter(List<string> queue, int minute, IReadOnlyDictionary<string, Operation> scheduled)
    {
        var left = 0;
        var right = queue.Count;
        while (left < right)
        {
            var middle = (left + right) / 2;
            if (scheduled[queue[middle]].End <= minute)
                left = middle + 1;
            else
                right = middle;
        }
        return left;
    }

    // Для каждого места объединяем соседние периоды, в которых хватает мощности.
    private static ResourcePlace[] BuildPlaces(Resource resource, int operationCount)
    {
        var capacity = Math.Min(operationCount, resource.Periods.Select(period => period.Capacity).DefaultIfEmpty().Max());
        var places = new ResourcePlace[capacity];
        for (var index = 0; index < capacity; index++)
        {
            var windows = new List<(int Start, int End)>();
            foreach (var period in resource.Periods.Where(period => period.Capacity > index))
            {
                if (windows.Count > 0 && windows[^1].End == period.Start)
                    windows[^1] = (windows[^1].Start, period.End);
                else
                    windows.Add((period.Start, period.End));
            }
            places[index] = new ResourcePlace(resource.Id, windows);
        }
        return places;
    }

    // Копируем очереди мест для независимого пробного размещения.
    public ResourceParking Clone() => new(byResource.ToDictionary(pair => pair.Key,
        pair => pair.Value.Select(place => place.Clone()).ToArray()));
}

// Храним окна доступности и очередь одного места на ресурсе.
internal sealed class ResourcePlace(string resource, IReadOnlyList<(int Start, int End)> windows)
{
    public string Resource => resource;
    public List<string> Queue { get; } = [];

    // Ищем первое непрерывное окно между допустимым стартом и следующей операцией.
    public int FindStart(int earliest, int duration, int until = int.MaxValue)
    {
        foreach (var (begin, end) in windows)
        {
            var start = Math.Max(earliest, begin);
            if (start >= until)
                break;
            var finish = Math.Min(end, until);
            if (duration <= finish - start)
                return start;
        }
        return -1;
    }

    // Оцениваем соседние паузы и изменение простоя при вставке в указанное окно.
    public PlacementContext DescribePlacement(int position, int start, int end, IReadOnlyDictionary<string, Operation> scheduled)
    {
        var firstDay = start / ScheduleHorizon.MinutesPerDay;
        var lastDay = (end - 1) / ScheduleHorizon.MinutesPerDay;
        var dayStart = firstDay * ScheduleHorizon.MinutesPerDay;
        var dayEnd = (lastDay + 1) * ScheduleHorizon.MinutesPerDay;
        var previousEnd = position > 0 ? scheduled[Queue[position - 1]].End : dayStart;
        var nextStart = position < Queue.Count ? scheduled[Queue[position]].Start : dayEnd;

        // Закрытые часы и паузы между днями не входят в простой места.
        int? before = previousEnd > dayStart ? CountOpenMinutes(previousEnd, start) : null;
        int? after = nextStart < dayEnd ? CountOpenMinutes(end, nextStart) : null;
        var busySpan = firstDay == lastDay && before.HasValue && after.HasValue ? end - start : 0;
        var opensDay = firstDay == lastDay ? before is null && after is null : before is null || after is null || lastDay > firstDay + 1;
        var startsIsland = firstDay == lastDay ? !opensDay && before != 0 && after != 0 : before > 0 || after > 0;
        var idleDelta = busySpan > 0 ? -busySpan : before.GetValueOrDefault() + after.GetValueOrDefault();
        return new(before, after, busySpan, idleDelta, opensDay, startsIsland, position == 0);
    }

    // Суммируем минуты доступности места в заданном интервале.
    private int CountOpenMinutes(int start, int end)
    {
        var left = 0;
        var right = windows.Count;
        while (left < right)
        {
            var middle = (left + right) / 2;
            if (windows[middle].End <= start)
                left = middle + 1;
            else
                right = middle;
        }

        var minutes = 0;
        for (var index = left; index < windows.Count && windows[index].Start < end; index++)
            minutes += Math.Min(end, windows[index].End) - Math.Max(start, windows[index].Start);
        return minutes;
    }

    // Сохраняем календарь места и копируем его очередь операций.
    public ResourcePlace Clone()
    {
        var clone = new ResourcePlace(resource, windows);
        clone.Queue.AddRange(Queue);
        return clone;
    }
}
