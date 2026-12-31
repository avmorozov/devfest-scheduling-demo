#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DevFest.Scheduling;

namespace DemoModules;

public sealed class GenerateOperations : IOperationGenerator
{
    internal static readonly int MaxActiveOrders = 0;

    private const int Sources = 7;
    private const int Rounds = 48;
    private const int ScoutWorkers = 2;
    private const int WorkingBeeWorkers = 3;
    private const int ScoutInterval = 4;
    private const int AbandonAfter = 12;
    private const int Seed = 5077;

    // Запускаем поиск пчелиной колонии и возвращаем лучший найденный план.
    public IReadOnlyList<Operation> Generate(IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources)
    {
        // Строим первый источник. Качество — просрочки, минуты опоздания, простой, финиш, в этом порядке.
        var plans = new BeePlans(orders, resources, new GenerateResources().StartDate);
        var first = plans.BuildBaseline();
        if (first.Plan.Count < 2)
            return first.Plan;

        var scouts = new ScoutBee(plans);
        var workingBees = new WorkingBee(plans);

        // Улей раздаёт задания, принимает результаты и хранит лучший план.
        var hive = new Hive(Sources, first, scouts, workingBees, ScoutWorkers, WorkingBeeWorkers, Seed, AbandonAfter);

        hive.FillHive();
        for (var round = 1; round <= Rounds; round++)
        {
            hive.SendWorkingBeesToEachSource();
            hive.SendWorkingBeesToPromisingSources();
            hive.SendScoutsToStalledSources();

            if (round % ScoutInterval == 0)
                hive.TryNewSource();
        }

        // Последняя локальная доработка вокруг оставшихся просроченных заказов.
        return plans.Refine(hive.Best).Plan;
    }
}

// Храним варианты плана, распределяем вылеты и запоминаем лучший результат.
internal sealed class Hive(int count, FoodSource initial, ScoutBee scouts, WorkingBee workingBees,
    int scoutWorkers, int workingBeeWorkers, int seed, int abandonAfter)
{
    private readonly FoodSource[] sources = Enumerable.Repeat(initial, count).ToArray();
    private readonly Random random = new(seed);
    private int scoutFlight;

    public FoodSource Best { get; private set; } = initial;
    private int Count => sources.Length;

    // Базовый источник остаётся первым. Другие источники строят два разведчика.
    public void FillHive() => ScoutSources(Enumerable.Range(1, Count - 1).ToArray());

    // Отправляем рабочую пчелу проверить соседний вариант для каждого источника.
    public void SendWorkingBeesToEachSource() => SearchSources(Enumerable.Range(0, Count).ToArray());

    // Чем выше источник в рейтинге, тем чаще он получает новый вылет.
    public void SendWorkingBeesToPromisingSources()
    {
        var ranked = RankSources();
        var proposed = Enumerable.Range(0, Count).Select(_ => ChooseByRank(ranked)).ToArray();
        SearchSources(proposed);
    }

    // Отправляем разведчиков заменить источники после серии неудачных попыток улучшения.
    public void SendScoutsToStalledSources() => ScoutSources(
        Enumerable.Range(0, Count).Where(index => sources[index].FailedAttempts >= abandonAfter).ToArray());

    // Просим разведчика построить новый план для замены худшего источника.
    public void TryNewSource()
    {
        var candidate = scouts.Discover(scoutFlight++, random.Next());
        if (candidate is not null)
            Replace(RankSources()[^1], candidate);
    }

    // Сначала назначаем каждому вылету номер и seed. Принятие результатов идёт строго по порядку.
    private void ScoutSources(int[] targets)
    {
        var flights = targets.Select(target => (Target: target, Flight: scoutFlight++, Seed: random.Next())).ToArray();
        var results = new FoodSource?[flights.Length];
        Parallel.For(0, flights.Length, new ParallelOptions { MaxDegreeOfParallelism = scoutWorkers }, index =>
        {
            var flight = flights[index];
            results[index] = scouts.Discover(flight.Flight, flight.Seed);
        });

        for (var index = 0; index < flights.Length; index++)
        {
            var target = flights[index].Target;
            Replace(target, results[index] ?? (sources[target] with { FailedAttempts = 0 }));
        }
    }

    // Разные источники можно исследовать параллельно. Вылеты к одному источнику идут по очереди.
    private void SearchSources(int[] targets)
    {
        var groups = targets.Select(target => (Target: target, Seed: random.Next()))
            .GroupBy(flight => flight.Target).Select(group => group.ToArray()).ToArray();
        var results = new (FoodSource Current, FoodSource Best)[groups.Length];
        Parallel.For(0, groups.Length, new ParallelOptions { MaxDegreeOfParallelism = workingBeeWorkers }, index =>
        {
            var flights = groups[index];
            var current = sources[flights[0].Target];
            var best = current;
            foreach (var flight in flights)
            {
                var candidate = workingBees.SearchNeighbor(current, flight.Seed);
                current = Accept(current, candidate);
                if (current.Quality.CompareTo(best.Quality) < 0)
                    best = current;
            }
            results[index] = (current, best);
        });

        for (var index = 0; index < results.Length; index++)
        {
            Replace(groups[index][0].Target, results[index].Current);
            Remember(results[index].Best);
        }
    }

    // Принимаем улучшение. После серии неудач допускаем иной план с малым ростом опоздания.
    private static FoodSource Accept(FoodSource current, FoodSource? candidate)
    {
        if (candidate is not null && candidate.Quality.CompareTo(current.Quality) < 0)
            return candidate;
        var failures = current.FailedAttempts + 1;
        var explore = candidate is not null
            && failures >= 4
            && candidate.Quality.LateOrders <= current.Quality.LateOrders
            && candidate.Quality.LateMinutes <= current.Quality.LateMinutes + 30
            && candidate.Plan.Zip(current.Plan).Any(pair =>
                pair.First.Id != pair.Second.Id || pair.First.Start != pair.Second.Start
                    || pair.First.Resource != pair.Second.Resource);
        var next = explore ? candidate! : current;
        return next with { FailedAttempts = failures };
    }

    // Возвращаем индексы источников от лучшего к худшему по общей метрике.
    private int[] RankSources() => Enumerable.Range(0, Count).OrderBy(index => sources[index].Quality).ToArray();

    // Случайно выбираем источник, давая больший вес лучшим позициям рейтинга.
    private int ChooseByRank(int[] ranked)
    {
        var ticket = random.Next(ranked.Length * (ranked.Length + 1) / 2);
        for (var rank = 0; rank < ranked.Length; rank++)
        {
            ticket -= ranked.Length - rank;
            if (ticket < 0)
                return ranked[rank];
        }
        return ranked[^1];
    }

    // Записываем новый вариант на место выбранного источника и сверяем с лучшим.
    private void Replace(int index, FoodSource source)
    {
        sources[index] = source;
        Remember(source);
    }

    // Обновляем лучший найденный план, если кандидат его улучшил.
    private void Remember(FoodSource source)
    {
        if (source.Quality.CompareTo(Best.Quality) < 0)
            Best = source;
    }
}

// Разведчик строит новый план из самостоятельно выбранной очереди заказов.
internal sealed class ScoutBee(BeePlans plans)
{
    // Первые вылеты сравнивают размеры заказов, следующие пробуют другие очереди и ширину пачки.
    public FoodSource? Discover(int flight, int seed)
    {
        var random = new Random(seed);
        var jitter = flight % 3 == 0 ? ScheduleHorizon.MinutesPerDay : 180;
        var route = flight switch
        {
            0 or 2 or 4 => plans.ByDeadline.OrderBy(order => order.Deadline ?? DateTime.MaxValue).ThenBy(order => order.Portions),
            1 or 3 or 5 => plans.ByDeadline.OrderBy(order => order.Deadline ?? DateTime.MaxValue).ThenByDescending(order => order.Portions),
            _ => plans.ByDeadline.OrderBy(order => order.Deadline is null)
                .ThenBy(order => (order.Deadline?.Ticks ?? 0) + random.Next(-jitter, jitter + 1) * TimeSpan.TicksPerMinute)
        };
        var options = flight switch
        {
            < 2 => new GreedyOptions(1),
            < 4 => new GreedyOptions(1, LongestFirst: true),
            _ => new GreedyOptions(random.Next(1, 7), random.Next(2) == 0)
        };
        return plans.TryBuild(() => plans.Pack(route.ToArray(), options, []), options, keepQueue: flight % 4 != 3);
    }
}

// Рабочая пчела ищет соседний план вокруг назначенного источника.
internal sealed class WorkingBee(BeePlans plans)
{
    // Меняем очередь заказов, перепланируем группу либо сдвигаем операции.
    public FoodSource? SearchNeighbor(FoodSource current, int seed)
    {
        var random = new Random(seed);
        var target = current.LateOrders.Length > 0 && random.Next(3) != 0
            ? current.LateOrders[random.Next(current.LateOrders.Length)]
            : current.Plan[random.Next(current.Plan.Count)].Order;
        var move = random.Next(4);
        var options = move == 0 && random.Next(4) == 0
            ? new GreedyOptions(random.Next(1, 7), random.Next(2) == 0)
            : current.Options;
        var keepQueue = move < 2 || random.Next(3) == 0;
        return plans.TryBuild(() => move switch
        {
            0 => plans.Pack(MoveOrder(current.Plan, target, random), options, []),
            1 when GenerateOperations.MaxActiveOrders == 0 => ReparkOrders(current.Plan, target, options, random),
            _ => MoveOperations(current.Plan, target, random, plans.Horizon)
        }, options, keepQueue);
    }

    // Переносим выбранный заказ в другую позицию общей очереди.
    private Order[] MoveOrder(IReadOnlyList<Operation> plan, string target, Random random)
    {
        var route = plan.Select(operation => operation.Order).Distinct().Select(id => plans.OrdersById[id]).ToList();
        var from = route.FindIndex(order => order.Id == target);
        var order = route[from];
        route.RemoveAt(from);
        var to = from > 0 && random.Next(3) != 0 ? random.Next(from) : random.Next(route.Count + 1);
        route.Insert(to, order);
        return route.ToArray();
    }

    // Перестраиваем выбранный заказ и несколько соседних, сохраняя остальные операции.
    private IReadOnlyList<Operation> ReparkOrders(IReadOnlyList<Operation> plan, string target, GreedyOptions options, Random random)
    {
        var pivot = plans.OrdersById[target];
        var neighbors = plans.Orders.Where(order => order.Id != target)
            .OrderBy(order => order.Deadline != pivot.Deadline).ThenBy(_ => random.Next()).Take(random.Next(1, 5));
        var picked = neighbors.Prepend(pivot).OrderBy(_ => random.Next()).ToArray();
        var pickedIds = picked.Select(order => order.Id).ToHashSet();
        var fixedPlan = plan.Where(operation => !pickedIds.Contains(operation.Order)).ToArray();
        return plans.Pack(picked, options, fixedPlan);
    }

    // Сдвигаем шаг или группу шагов выбранного заказа относительно соседней операции.
    private static IReadOnlyList<Operation> MoveOperations(
        IReadOnlyList<Operation> plan, string target, Random random, int horizon)
    {
        var operations = plan.ToArray();
        var source = Enumerable.Range(0, operations.Length).Where(index => operations[index].Order == target).ToArray();
        var first = source[random.Next(source.Length)];
        var anchor = operations[first];
        var lane = Enumerable.Range(0, operations.Length)
            .Where(index => operations[index].Resource == anchor.Resource)
            .OrderBy(index => operations[index].Start)
            .ToArray();
        var position = Array.IndexOf(lane, first);

        // Большой ход сдвигает все шаги заказа или группу на одной дорожке.
        var scope = random.Next(5);
        var block = scope < 2;
        var window = block || random.Next(3) == 0
            ? lane.AsEnumerable()
            : lane.Skip(Math.Max(0, position - 12)).Take(Math.Min(position, 12) + 13);
        var candidates = window.Where(index => operations[index].Order != target
            && operations[index].Start != anchor.Start).ToArray();
        // Без операции другого заказа ход не меняет очередь выбранного участка.
        if (candidates.Length == 0)
            return plan;

        var earlier = candidates.Where(index => operations[index].Start < anchor.Start).ToArray();
        var targets = earlier.Length > 0 && random.Next(3) != 0 ? earlier : candidates;
        var other = targets[random.Next(targets.Length)];
        var destination = operations[other].Start;
        var moved = scope switch
        {
            0 => source,
            1 => lane.Where(index => operations[index].Order == target).ToArray(),
            _ => [first]
        };
        var earliest = moved.Min(index => operations[index].Start);
        var latest = moved.Max(index => operations[index].End);
        // Группа должна целиком остаться в календаре.
        var shift = Math.Clamp(destination - anchor.Start + random.Next(-2, 3),
            -earliest, horizon - latest);
        foreach (var index in moved)
            operations[index] = operations[index] with { Start = operations[index].Start + shift };
        if (!block && random.Next(2) == 0)
        {
            operations[other] = operations[other] with
            {
                Start = Math.Min(anchor.Start, horizon - operations[other].Duration)
            };
        }
        return operations;
    }
}

// Строим и оцениваем планы на общем календаре, отсчитывая дедлайны от его начала.
internal sealed class BeePlans(IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources, DateOnly startDate)
{
    private readonly Dictionary<string, long> deadlines = orders.Where(order => order.Deadline.HasValue)
        .ToDictionary(order => order.Id, order => (order.Deadline!.Value - startDate.ToDateTime(TimeOnly.MinValue)).Ticks);
    public IReadOnlyList<Order> Orders => orders;
    public IReadOnlyDictionary<string, Order> OrdersById { get; } = orders.ToDictionary(order => order.Id);
    public Order[] ByDeadline { get; } = orders.OrderBy(order => order.Deadline ?? DateTime.MaxValue)
        .ThenBy(order => order.Priority).ToArray();
    public int Horizon { get; } = ScheduleHorizon.FromResources(resources);

    // Строим, выравниваем и оцениваем исходный план в порядке дедлайнов.
    public FoodSource BuildBaseline()
    {
        var options = new GreedyOptions(1);
        return Score(Align(Pack(ByDeadline, options, []), keepQueue: true), options);
    }

    // Расставляем заказы в заданном порядке с учётом уже занятых окон.
    public IReadOnlyList<Operation> Pack(IReadOnlyList<Order> route, GreedyOptions options, IReadOnlyList<Operation> fixedPlan) =>
        GreedyPlanBuilder.Build(route, resources, options, fixedPlan);

    // Возвращаем выровненный и оценённый вариант, если его удалось разместить.
    public FoodSource? TryBuild(Func<IReadOnlyList<Operation>> makePlan, GreedyOptions options, bool keepQueue)
    {
        try
        {
            return Score(Align(makePlan(), keepQueue), options);
        }
        catch (InvalidOperationException)
        {
            // Вариант может создать цикл или выйти за календарь.
            return null;
        }
    }

    // Пересчитываем старты по технологии и, при необходимости, по очереди ресурсов.
    private IReadOnlyList<Operation> Align(IReadOnlyList<Operation> plan, bool keepQueue) =>
        new AlignOrders().Align(plan, resources, keepQueue ? ResourceOrderLink.FromPlan(plan) : []);

    // После основных раундов проверяем небольшие перестановки у просроченных заказов.
    public FoodSource Refine(FoodSource source)
    {
        // В конце проверяем короткие перестановки вокруг просроченных заказов.
        for (var pass = 0; pass < 4; pass++)
        {
            var previous = source;
            foreach (var target in previous.LateOrders.Take(4))
                ImproveOrder(target);

            // Если целый проход не дал улучшения, повторять его незачем.
            if (ReferenceEquals(previous, source))
                break;
        }
        return source;

        // Пробуем перенести шаг заказа перед более ранними операциями на том же ресурсе.
        void ImproveOrder(string target)
        {
            var operations = source.Plan.ToArray();
            for (var index = 0; index < operations.Length; index++)
            {
                var operation = operations[index];
                if (operation.Order != target)
                    continue;

                var earlier = Enumerable.Range(0, operations.Length)
                    .Where(other => operations[other].Resource == operation.Resource
                        && operations[other].Order != target && operations[other].Start < operation.Start)
                    .OrderByDescending(other => operations[other].Start)
                    .Take(6);
                foreach (var other in earlier)
                {
                    var candidate = operations.ToArray();
                    candidate[index] = operation with { Start = Math.Max(0, candidate[other].Start - 1) };
                    Compare(candidate, keepQueue: true);

                    candidate[other] = candidate[other] with
                    {
                        Start = Math.Min(operation.Start, Horizon - candidate[other].Duration)
                    };
                    Compare(candidate, keepQueue: true);
                    Compare(candidate, keepQueue: false);
                }
            }
        }

        // В финальной доработке принимаем только план с лучшей оценкой.
        void Compare(Operation[] plan, bool keepQueue)
        {
            if (TryBuild(() => plan, source.Options, keepQueue) is { } candidate
                && candidate.Quality.CompareTo(source.Quality) < 0)
                source = candidate;
        }
    }

    // Сравниваем планы по числу просрочек, минутам опоздания, простою и финишу.
    private FoodSource Score(IReadOnlyList<Operation> plan, GreedyOptions options)
    {
        var lateOrders = new List<(string Id, long Delay)>();
        long lateMinutes = 0;
        foreach (var order in plan.GroupBy(operation => operation.Order))
        {
            if (!deadlines.TryGetValue(order.Key, out var due))
                continue;

            var delay = order.Max(operation => operation.End) * TimeSpan.TicksPerMinute - due;
            if (delay > 0)
            {
                lateOrders.Add((order.Key, delay));
                lateMinutes += (delay + TimeSpan.TicksPerMinute - 1) / TimeSpan.TicksPerMinute;
            }
        }

        var byResource = plan.ToLookup(operation => operation.Resource);
        var idle = resources.Sum(resource => IdleMinutes(resource, byResource[resource.Id]));
        return new(plan, new PlanQuality(lateOrders.Count, lateMinutes, idle, plan.Select(operation => operation.End).DefaultIfEmpty().Max()), lateOrders.OrderBy(order => order.Delay).Select(order => order.Id).ToArray(), options);
    }

    // Считаем свободную мощность между первой и последней операциями каждого дня.
    private static long IdleMinutes(Resource resource, IEnumerable<Operation> operations)
    {
        var assigned = operations.ToArray();
        if (assigned.Length == 0)
            return 0;

        var firstDay = assigned.Min(operation => operation.Start) / ScheduleHorizon.MinutesPerDay;
        var lastDay = (assigned.Max(operation => operation.End) - 1) / ScheduleHorizon.MinutesPerDay;
        long idle = 0;
        for (var day = firstDay; day <= lastDay; day++)
        {
            var dayStart = day * ScheduleHorizon.MinutesPerDay;
            var dayEnd = dayStart + ScheduleHorizon.MinutesPerDay;
            var today = assigned.Where(operation => operation.Start < dayEnd && operation.End > dayStart).ToArray();
            if (today.Length == 0)
                continue;

            var start = Math.Max(dayStart, today.Min(operation => operation.Start));
            var end = Math.Min(dayEnd, today.Max(operation => operation.End));
            var available = resource.Periods.Sum(period =>
                (long)period.Capacity * Overlap(start, end, period.Start, period.End));
            var busy = today.Sum(operation => (long)Overlap(start, end, operation.Start, operation.End));
            idle += available - busy;
        }

        return idle;
    }

    // Считаем, сколько минут пересекаются два интервала.
    private static int Overlap(int firstStart, int firstEnd, int secondStart, int secondEnd) =>
        Math.Max(0, Math.Min(firstEnd, secondEnd) - Math.Max(firstStart, secondStart));
}

internal readonly record struct PlanQuality(int LateOrders, long LateMinutes, long IdleMinutes, int Finish)
    : IComparable<PlanQuality>
{
    // Каждый следующий показатель используется только при равенстве предыдущих.
    public int CompareTo(PlanQuality other) => (LateOrders, LateMinutes, IdleMinutes, Finish)
        .CompareTo((other.LateOrders, other.LateMinutes, other.IdleMinutes, other.Finish));
}

internal sealed record FoodSource(IReadOnlyList<Operation> Plan, PlanQuality Quality, string[] LateOrders,
    GreedyOptions Options, int FailedAttempts = 0);

internal static class GreedyPlanBuilder
{
    // Строим план для одной очереди заказов, которую предложил ABC.
    public static IReadOnlyList<Operation> Build(
        IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources, GreedyOptions options,
        IReadOnlyList<Operation> fixedPlan)
    {
        var parking = new ResourceParking(resources);
        var admission = new OrderAdmission(GenerateOperations.MaxActiveOrders);
        var plan = new List<Operation>(fixedPlan);
        ReserveFixedOperations(parking, fixedPlan);

        foreach (var group in orders.Chunk(GenerateOperations.MaxActiveOrders > 0 ? 1 : options.Window))
        {
            // Готовим рецепты и узнаём, когда группе разрешено начать.
            var released = admission.ReleaseBeforeNext();
            var earliestOrderStart = released.Select(operation => operation.End).DefaultIfEmpty().Max();
            var jobs = group.Select(order => PrepareJob(order, resources, options)).ToArray();

            // Размещаем шаги вперемешку, чтобы крупный заказ не занял все удобные окна.
            ParkJobSteps(jobs, parking, earliestOrderStart);

            foreach (var job in jobs)
            {
                var placed = job.Placed.Values.ToArray();
                admission.Add(placed);
                plan.AddRange(placed.OrderBy(operation => operation.Step));
            }
        }

        return plan;
    }

    // Сохраняем занятые окна заказов, которые сейчас не перепланируем.
    private static void ReserveFixedOperations(ResourceParking parking, IReadOnlyList<Operation> fixedPlan)
    {
        foreach (var operation in fixedPlan)
            parking.Reserve(operation.Resource, operation.Start, operation.End);
    }

    // Нумеруем шаги по рецепту. При необходимости начинаем с самых длинных независимых шагов.
    private static Job PrepareJob(Order order, IReadOnlyList<Resource> resources, GreedyOptions options)
    {
        var steps = BorschtTechnology.Build(order, resources)
            .Select((step, index) => (Step: step, Number: index + 1));
        if (options.LongestFirst)
            steps = steps.OrderByDescending(item => item.Step.Predecessors.Count == 0 ? item.Step.Duration : 0);
        return new(order, steps.ToArray());
    }

    // На каждом круге размещаем очередной шаг каждого заказа в первом допустимом окне.
    private static void ParkJobSteps(Job[] jobs, ResourceParking parking, int earliestOrderStart)
    {
        var longestJob = jobs.Max(job => job.Steps.Length);
        for (var stepIndex = 0; stepIndex < longestJob; stepIndex++)
        {
            foreach (var job in jobs)
            {
                if (stepIndex >= job.Steps.Length)
                    continue;

                var (step, stepNumber) = job.Steps[stepIndex];
                var predecessors = step.Predecessors.Select(key => job.Placed[key]).ToArray();
                var earliest = predecessors.Select(operation => operation.End).DefaultIfEmpty(earliestOrderStart).Max();
                var (resource, start) = parking.Park(
                    step.AllowedResources, earliest, step.Duration, $"{step.Name}, заказ {job.Order.Id}");
                job.Placed.Add(step.Key, new Operation(
                    $"{job.Order.Id}:{stepNumber}", job.Order.Id, stepNumber, step.Name, resource, start, step.Duration,
                    predecessors.Select(predecessor => predecessor.Id).ToArray(), step.AllowedResources));
            }
        }
    }

    private sealed record Job(Order Order, (TechnologyStep Step, int Number)[] Steps)
    {
        public Dictionary<string, Operation> Placed { get; } = new();
    }
}

// В режиме с лимитом следующий заказ ждёт полного завершения одного из открытых.
internal sealed class OrderAdmission(int limit)
{
    private readonly PriorityQueue<Operation[], (int End, int Sequence)> active = new();
    private int sequence;

    // При заполненном лимите берём заказ, который завершится первым.
    public IReadOnlyList<Operation> ReleaseBeforeNext() =>
        limit > 0 && active.Count >= limit ? active.Dequeue() : [];

    // Запоминаем финиш заказа и его конечные операции.
    public void Add(IReadOnlyList<Operation> operations)
    {
        if (limit <= 0 || operations.Count == 0)
            return;

        var usedAsPredecessor = operations.SelectMany(operation => operation.Predecessors ?? []).ToHashSet();
        var terminal = operations.Where(operation => !usedAsPredecessor.Contains(operation.Id)).ToArray();
        active.Enqueue(terminal, (operations.Max(operation => operation.End), sequence++));
    }
}

internal readonly record struct GreedyOptions(int Window, bool LongestFirst = false);
