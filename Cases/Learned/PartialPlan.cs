#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using DevFest.Scheduling;

namespace DemoModules;

internal sealed record OperationCandidate(int OperationIndex, string OperationId, int NotBefore, int Start, string Resource,
    int PlaceIndex, int QueueIndex, int End, int OrderIndex, int? DeadlineMinutes, int CriticalPathMinutes,
    int EarliestStart, int? OrderStart, PlacementContext Placement, int ResourceIdleDelta, float[] Features);

internal sealed class PartialPlan
{
    internal static readonly string[] FeatureNames =
    [
        "duration_hours", "earliest_start_days", "not_before_days", "start_days", "shift_hours", "critical_path_hours",
        "has_deadline", "slack_hours", "priority", "portions", "order_progress", "order_span_increase_hours",
        "order_has_started", "order_start_days", "day_fraction", "tech_ready_hours", "plan_progress",
        "deadline_reserve_hours", "neighbor_work_hours", "place_gap_before_hours", "place_gap_after_hours",
        "place_has_before_today", "place_has_after_today", "place_within_busy_span_hours", "place_idle_delta_hours",
        "place_opens_day", "place_creates_island", "place_is_first_chronologically", "resource_idle_delta_hours"
    ];

    private const int MinutesPerDay = 24 * 60;
    private const int DeadlineBuffer = 90;

    private readonly IReadOnlyList<Order> orders;
    private readonly OperationNode[] operations;
    private readonly int?[] deadlines;
    private readonly int[] orderSizes;
    private readonly int[] orderWorkloads;
    private readonly int[][] deadlineNeighbors;
    private readonly ResourceParking parking;
    private readonly ResourceActivity resourceActivity;
    private readonly int[] pendingPredecessors;
    private readonly int[] orderStart;
    private readonly int[] orderRelease;
    private readonly int[] orderEnd;
    private readonly int[] orderRemaining;
    private readonly Operation?[] placedByIndex;
    private readonly Dictionary<string, Operation> placedById;
    private readonly Dictionary<string, int> notBeforeById;
    private readonly List<Operation> plan;

    // Создаём пустой план и переводим дедлайны в минуты от начала календаря.
    public PartialPlan(OperationGraph graph, IReadOnlyList<Resource> resources, DateOnly startDate)
    {
        orders = graph.Orders;
        var origin = startDate.ToDateTime(TimeOnly.MinValue);
        deadlines = orders.Select(order => order.Deadline is { } deadline
            ? (int?)Math.Clamp((deadline - origin).TotalMinutes, -500_000_000, 500_000_000) : null).ToArray();

        orderSizes = graph.OrderSizes;
        operations = graph.Operations;
        orderWorkloads = EstimateOrderWorkloads(operations, orders.Count, resources);
        deadlineNeighbors = deadlines.Select((value, index) => Enumerable.Range(0, orders.Count)
            .Where(other => other != index && value is { } due && deadlines[other] is { } next
                && due / MinutesPerDay == next / MinutesPerDay && Math.Abs((long)next - due) <= 210)
            .ToArray()).ToArray();
        parking = new ResourceParking(resources, operations.Length);
        resourceActivity = new(resources);
        pendingPredecessors = operations.Select(draft => draft.Predecessors.Length).ToArray();
        orderStart = Enumerable.Repeat(int.MaxValue, orders.Count).ToArray();
        orderRelease = new int[orders.Count];
        orderEnd = new int[orders.Count];
        orderRemaining = (int[])orderSizes.Clone();
        placedByIndex = new Operation?[operations.Length];
        placedById = new(operations.Length);
        notBeforeById = new(operations.Length);
        plan = new(operations.Length);
    }

    // Копируем изменяемое состояние плана, используя общий граф и параметры заказов.
    private PartialPlan(PartialPlan source)
    {
        orders = source.orders;
        operations = source.operations;
        deadlines = source.deadlines;
        orderSizes = source.orderSizes;
        orderWorkloads = source.orderWorkloads;
        deadlineNeighbors = source.deadlineNeighbors;
        parking = source.parking.Clone();
        resourceActivity = source.resourceActivity.Clone();
        pendingPredecessors = (int[])source.pendingPredecessors.Clone();
        orderStart = (int[])source.orderStart.Clone();
        orderRelease = (int[])source.orderRelease.Clone();
        orderEnd = (int[])source.orderEnd.Clone();
        orderRemaining = (int[])source.orderRemaining.Clone();
        placedByIndex = (Operation?[])source.placedByIndex.Clone();
        placedById = new(source.placedById);
        notBeforeById = new(source.notBeforeById);
        plan = new(source.plan);
    }

    public int UnplacedOperationCount => operations.Length - plan.Count;

    // Операция готова, как только в план добавлены все её предшественники.
    public IEnumerable<int> GetReadyOperations()
    {
        for (var index = 0; index < operations.Length; index++)
        {
            if (pendingPredecessors[index] == 0 && placedByIndex[index] is null)
                yield return index;
        }
    }

    // Для каждой готовой операции ищем допустимые окна и собираем признаки модели.
    public List<OperationCandidate> BuildStartVariants(IEnumerable<int> readyOperations)
    {
        var candidates = new List<OperationCandidate>();
        var neighborWork = EstimateWorkNearDeadlines();
        foreach (var index in readyOperations)
            OfferStarts(index, neighborWork[operations[index].OrderIndex], candidates);
        return candidates;
    }

    // Проверяем и занимаем выбранное окно, затем открываем готовые операции.
    public void PlaceInFreeWindow(OperationCandidate candidate)
    {
        var index = candidate.OperationIndex;
        var draft = operations[index];
        var order = draft.OrderIndex;
        if (pendingPredecessors[index] != 0 || placedByIndex[index] is not null || draft.Operation.Id != candidate.OperationId)
            throw new InvalidOperationException("Операция уже размещена или ещё не готова по технологии.");

        var place = parking.Place(candidate.Resource, candidate.PlaceIndex);
        var position = candidate.QueueIndex;
        var earliest = EarliestFromTechnology(draft);
        var release = orderRemaining[order] == orderSizes[order] && candidate.Start > candidate.EarliestStart
            ? candidate.Start : orderRelease[order];
        var notBefore = Math.Max(release, candidate.NotBefore);
        if (position > 0)
            earliest = Math.Max(earliest, placedById[place.Queue[position - 1]].End);
        var until = position < place.Queue.Count ? placedById[place.Queue[position]].Start : int.MaxValue;
        var start = AlignOrders.FindStart(draft.Operation, place, earliest, notBefore, until);
        if (start != candidate.Start)
            throw new InvalidOperationException("Окно для операции изменилось. Пересчитайте варианты размещения.");

        // Вставляем только в свободное окно. Новый предшественник следующей операции заканчивается до её старта.
        // Её старый старт остаётся минимальным, поэтому выравнивание не сдвигает уже размещённую часть плана.
        var placed = draft.Operation with { Resource = place.Resource, Start = start };
        place.Queue.Insert(position, placed.Id);
        placedByIndex[index] = placed;
        placedById.Add(placed.Id, placed);
        notBeforeById.Add(placed.Id, notBefore);
        plan.Add(placed);
        resourceActivity.Include(placed);
        // Независимые нарезки не должны начинаться раньше отложенного старта заказа.
        orderRelease[order] = release;
        orderStart[order] = Math.Min(orderStart[order], start);
        orderEnd[order] = Math.Max(orderEnd[order], placed.End);
        orderRemaining[order]--;
        foreach (var successor in draft.Successors)
            pendingPredecessors[successor]--;
    }

    // Возвращаем итоговое выравнивание с выбранными очередями и границами старта.
    public IReadOnlyList<Operation> GetAlignedPlan() => AlignOrders.AlignPlaced(plan, parking.Places, [], notBeforeById);
    // Оцениваем остаток работы соседних заказов с близкими дедлайнами.
    private int[] EstimateWorkNearDeadlines()
    {
        var neighborWork = new int[orders.Count];
        for (var order = 0; order < orders.Count; order++)
        {
            foreach (var other in deadlineNeighbors[order])
                neighborWork[order] += orderWorkloads[other] * orderRemaining[other] / orderSizes[other];
        }
        return neighborWork;
    }

    // Предлагаем ближайшее окно и, для нового заказа, варианты с отложенным стартом.
    private void OfferStarts(int index, int neighborWork, List<OperationCandidate> candidates)
    {
        var draft = operations[index];
        var order = draft.OrderIndex;
        var techReady = EarliestFromTechnology(draft);
        var earliest = Math.Max(techReady, orderRelease[order]);
        if (parking.Find(draft.Operation, earliest, placedById) is not { } first)
            return;

        var reserve = orderWorkloads[order] + DeadlineBuffer + Math.Min(210, neighborWork / 2);
        candidates.Add(CreateCandidate(index, earliest, first, techReady, first.Start, reserve, neighborWork));

        // Отложить можно начало заказа. Начатую работу продолжаем в ближайшем окне.
        if (orderRemaining[order] == orderSizes[order])
            OfferDelayedStarts(index, first, techReady, reserve, neighborWork, candidates);
    }

    // Предлагаем до трёх поздних окон, оставляя запас для завершения заказа.
    private void OfferDelayedStarts(int index, ParkingOption first, int techReady, int reserve,
        int neighborWork, List<OperationCandidate> candidates)
    {
        var draft = operations[index];
        var deadline = deadlines[draft.OrderIndex];
        var latest = deadline is { } due ? due - reserve : first.Start + 30;
        var span = latest - first.Start;
        if (span < 5)
            return;

        // До трёх поздних стартов. Каждый оставляет целому заказу запас до конца смены и срока.
        var firstDelay = Math.Max(5, span / 3);
        var middleDelay = Math.Max(firstDelay + 1, span * 2 / 3);
        var previousStart = first.Start;
        for (var choice = 0; choice < 3; choice++)
        {
            var bound = first.Start + (choice == 0 ? firstDelay : choice == 1 ? middleDelay : span);
            if (bound <= previousStart || bound > latest)
                continue;
            if (parking.Find(draft.Operation, bound, placedById, requiredOpenMinutes: reserve) is not { } next
                || next.Start > latest)
                continue;
            candidates.Add(CreateCandidate(index, next.Start, next, techReady, first.Start, reserve, neighborWork));
            previousStart = next.Start;
        }
    }

    // Определяем технологически ранний старт по последнему финишу предшественников.
    private int EarliestFromTechnology(OperationNode draft)
    {
        var earliest = 0;
        foreach (var predecessor in draft.Predecessors)
            earliest = Math.Max(earliest, placedByIndex[predecessor]!.End);
        return earliest;
    }

    // Собираем вариант размещения и его признаки в порядке, ожидаемом моделью.
    private OperationCandidate CreateCandidate(int index, int notBefore, ParkingOption parkingOption, int techReady, int earliest,
        int reserve, int neighbors)
    {
        var draft = operations[index];
        var order = draft.OrderIndex;
        var deadline = deadlines[order];
        var start = parkingOption.Start;
        var end = start + draft.Operation.Duration;
        var placement = parkingOption.Place.DescribePlacement(parkingOption.QueueIndex, start, end, placedById);
        var resourceIdleDelta = resourceActivity.IdleDelta(parkingOption.Place.Resource, start, end);
        var previousStart = orderRemaining[order] < orderSizes[order] ? (int?)orderStart[order] : null;
        var span = previousStart is { } began
            ? Math.Max(orderEnd[order], end) - Math.Min(began, start) - (orderEnd[order] - began)
            : draft.Operation.Duration;

        float[] features =
        [
            Hours(draft.Operation.Duration), Days(earliest), Days(notBefore), Days(start), Hours(start - earliest),
            Hours(draft.CriticalPath), deadline.HasValue ? 1 : 0,
            deadline is { } due ? Hours(due - start - draft.CriticalPath) : 0,
            Math.Clamp(orders[order].Priority / 30f, 0, 4), Math.Clamp(orders[order].Portions / 100f, 0, 4),
            1 - (float)orderRemaining[order] / orderSizes[order], Hours(span), previousStart.HasValue ? 1 : 0,
            previousStart is { } value ? Days(value) : 0, (float)(start % MinutesPerDay) / MinutesPerDay,
            Hours(start - techReady), (float)plan.Count / operations.Length,
            deadline is { } limit ? Hours(limit - start - reserve) : 0, Hours(neighbors),
            Hours(placement.GapBefore.GetValueOrDefault()), Hours(placement.GapAfter.GetValueOrDefault()),
            placement.GapBefore.HasValue ? 1 : 0, placement.GapAfter.HasValue ? 1 : 0,
            Hours(placement.BusySpanMinutes), Hours(placement.IdleDelta), placement.OpensDay ? 1 : 0,
            placement.CreatesIsland ? 1 : 0, placement.ChronologicalFirstUse ? 1 : 0, Hours(resourceIdleDelta)
        ];
        return new(index, draft.Operation.Id, notBefore, start, parkingOption.Place.Resource, parkingOption.PlaceIndex,
            parkingOption.QueueIndex, end, order, deadline, draft.CriticalPath, earliest, previousStart, placement, resourceIdleDelta, features);
    }

    // Переводим минуты в часы и ограничиваем диапазон признака.
    private static float Hours(int minutes) => Math.Clamp(minutes / 60f, -48, 48);
    // Переводим минуты от начала календаря в доли суток.
    private static float Days(int minutes) => minutes / (float)MinutesPerDay;

    // Оцениваем время каждого заказа по мощности ресурсов и критическому пути.
    private static int[] EstimateOrderWorkloads(OperationNode[] operations, int orderCount, IReadOnlyList<Resource> resources)
    {
        var capacities = resources.ToDictionary(resource => resource.Id,
            resource => resource.Periods.Select(period => period.Capacity).DefaultIfEmpty().Max());
        var estimates = new int[orderCount];
        foreach (var order in operations.GroupBy(draft => draft.OrderIndex))
        {
            // Складываем минимальное рабочее время по видам операций и учитываем самый длинный путь рецепта.
            var workload = order.GroupBy(draft => draft.Operation.AllowedResources?.FirstOrDefault())
                .Sum(steps =>
                {
                    var allowed = steps.First().Operation.AllowedResources ?? [];
                    var capacity = Math.Max(1, allowed.Sum(resource => capacities[resource]));
                    return (int)Math.Ceiling(steps.Sum(step => step.Operation.Duration) / (double)capacity);
                });
            estimates[order.Key] = Math.Max(workload, order.Max(step => step.CriticalPath));
        }
        return estimates;
    }

    // Возвращаем снимок уже размещённых операций.
    public IReadOnlyList<Operation> GetPlan() => plan.ToArray();

    // Создаём независимую копию частичного плана для пробного размещения.
    public PartialPlan Clone() => new(this);
}

internal sealed record OperationNode(Operation Operation, int OrderIndex, int[] Predecessors, int[] Successors,
    int CriticalPath);

internal sealed class OperationGraph
{
    public IReadOnlyList<Order> Orders { get; }
    public int[] OrderSizes { get; }
    public OperationNode[] Operations { get; }

    // Разворачиваем рецепты в независимые нарезки, варки и розливы со связями.
    public static OperationGraph Build(IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources)
    {
        var result = new List<OperationNode>();
        var orderSizes = new int[orders.Count];
        for (var orderIndex = 0; orderIndex < orders.Count; orderIndex++)
        {
            var order = orders[orderIndex];
            var steps = BorschtTechnology.Build(order, resources).ToArray();
            orderSizes[orderIndex] = steps.Length;
            var indices = new Dictionary<string, int>();
            var successors = steps.Select(_ => new List<int>()).ToArray();
            var offset = result.Count;
            for (var step = 0; step < steps.Length; step++)
            {
                var technology = steps[step];
                var prerequisites = technology.Predecessors.Select(key => indices[key]).ToArray();
                var operation = new Operation($"{order.Id}:{step + 1}", order.Id, step + 1, technology.Name, "", 0,
                    technology.Duration, prerequisites.Select(index => result[index].Operation.Id).ToArray(), technology.AllowedResources);
                result.Add(new(operation, orderIndex, prerequisites, [], technology.Duration));
                indices.Add(technology.Key, offset + step);
                foreach (var prerequisite in prerequisites)
                    successors[prerequisite - offset].Add(offset + step);
            }

            for (var step = steps.Length - 1; step >= 0; step--)
            {
                var index = offset + step;
                var draft = result[index];
                var remaining = successors[step].Select(successor => result[successor].CriticalPath).DefaultIfEmpty().Max();
                result[index] = draft with { Successors = successors[step].ToArray(), CriticalPath = draft.Operation.Duration + remaining };
            }
        }
        return new(orders, orderSizes, result.ToArray());
    }

    // Сохраняем заказы, число их шагов и построенный граф операций.
    private OperationGraph(IReadOnlyList<Order> orders, int[] orderSizes, OperationNode[] operations)
    {
        Orders = orders;
        OrderSizes = orderSizes;
        Operations = operations;
    }
}

internal sealed class ResourceActivity
{
    private const int Day = 24 * 60;
    private readonly Dictionary<string, IReadOnlyList<CapacityPeriod>> periods;
    private readonly Dictionary<(string Resource, int Day), (int First, int Last)> dailyBounds;

    // Подготавливаем календари мощности и пустую историю операций по дням.
    public ResourceActivity(IReadOnlyList<Resource> resources)
        : this(resources.ToDictionary(resource => resource.Id, resource => resource.Periods), new()) { }

    // Сохраняем общий календарь мощности и отдельное состояние дневных границ.
    private ResourceActivity(Dictionary<string, IReadOnlyList<CapacityPeriod>> periods,
        Dictionary<(string Resource, int Day), (int First, int Last)> dailyBounds)
    {
        this.periods = periods;
        this.dailyBounds = dailyBounds;
    }

    // Копируем границы активности для независимого расчёта простоя.
    public ResourceActivity Clone() => new(periods, new(dailyBounds));

    // Оцениваем изменение метрики Ганта при вставке. Занятость всех мест учитывается вместе.
    public int IdleDelta(string resource, int start, int end)
    {
        var change = start - end;
        for (var day = start / Day; day <= (end - 1) / Day; day++)
        {
            var first = Math.Max(start, day * Day);
            var last = Math.Min(end, (day + 1) * Day);
            if (dailyBounds.TryGetValue((resource, day), out var current))
            {
                change += CapacityMinutes(resource, first, current.First);
                change += CapacityMinutes(resource, current.Last, last);
            }
            else
            {
                change += CapacityMinutes(resource, first, last);
            }
        }
        return change;
    }

    // Запоминаем первую и последнюю операции ресурса в каждом затронутом дне.
    public void Include(Operation operation)
    {
        for (var day = operation.Start / Day; day <= (operation.End - 1) / Day; day++)
        {
            var first = Math.Max(operation.Start, day * Day);
            var last = Math.Min(operation.End, (day + 1) * Day);
            var key = (operation.Resource, day);
            dailyBounds[key] = dailyBounds.TryGetValue(key, out var current)
                ? (Math.Min(first, current.First), Math.Max(last, current.Last))
                : (first, last);
        }
    }

    // Суммируем доступную мощность ресурса за указанный интервал.
    private int CapacityMinutes(string resource, int start, int end)
    {
        if (end <= start)
            return 0;
        var minutes = 0;
        foreach (var period in periods[resource])
        {
            if (period.Start >= end)
                break;
            var overlap = Math.Min(end, period.End) - Math.Max(start, period.Start);
            minutes += period.Capacity * Math.Max(0, overlap);
        }
        return minutes;
    }
}
