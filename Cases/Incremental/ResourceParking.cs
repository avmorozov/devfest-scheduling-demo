#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

// Разбиваем календари ресурсов на параллельные места для операций.
internal sealed class ResourceParking(IReadOnlyList<Resource> resources, int operationCount)
{
    private readonly Dictionary<string, ResourcePlace[]> byResource =
        resources.ToDictionary(resource => resource.Id, resource => BuildPlaces(resource, operationCount));

    public IEnumerable<ResourcePlace> Places => byResource.Values.SelectMany(places => places);

    // Вставляем операцию в ближайшее свободное окно на одном из допустимых мест.
    public Operation Insert(Operation draft, int earliest, IReadOnlyDictionary<string, Operation> scheduled)
    {
        ResourcePlace? selected = null;
        var index = 0;
        var start = int.MaxValue;
        foreach (var resource in draft.AllowedResources ?? [])
        {
            foreach (var place in byResource[resource])
            {
                var from = earliest;
                for (var position = 0; position <= place.Queue.Count; position++)
                {
                    var next = position < place.Queue.Count ? scheduled[place.Queue[position]] : null;
                    var window = place.FindStart(from, draft.Duration, next?.Start ?? int.MaxValue);
                    if (window >= 0)
                    {
                        if (window < start)
                        {
                            selected = place;
                            index = position;
                            start = window;
                        }
                        break;
                    }
                    if (next is not null)
                        from = Math.Max(from, next.End);
                }
            }
        }

        if (selected is null)
            throw new InvalidOperationException($"Для операции «{draft.Name}» нет свободного окна на допустимых ресурсах.");
        selected.Queue.Insert(index, draft.Id);
        return draft with { Resource = selected.Resource, Start = start };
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
}
