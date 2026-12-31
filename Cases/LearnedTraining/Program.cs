using System.Diagnostics;
using System.Text.Json;
using DemoModules;
using DevFest.Scheduling;
using DevFest.Scheduling.Engine;

return args switch
{
    ["dataset", var path] => TrainingData.Build(path, 260, 50, 40),
    ["dataset", var path, var train, var validation, var test] =>
        TrainingData.Build(path, int.Parse(train), int.Parse(validation), int.Parse(test)),
    ["evaluate", var models, var output] => TrainingData.Evaluate(models, output, 32),
    ["evaluate", var models, var output, var count] =>
        TrainingData.Evaluate(models, output, int.Parse(count)),
    ["evaluate", var models, var output, var count, var firstSeed] =>
        TrainingData.Evaluate(models, output, int.Parse(count), int.Parse(firstSeed)),
    ["showcase", var models, var output] => TrainingData.Evaluate(models, output, 160, 80_000, showcase: true),
    ["scores", var model, var dataset] => TrainingData.Scores(model, dataset),
    _ => Help()
};

static int Help()
{
    Console.Error.WriteLine("dataset <jsonl> [train validation test] | evaluate <models> <json> [scenarios [firstSeed]] | showcase <models> <json> | scores <model> <jsonl>");
    return 1;
}

internal static class TrainingData
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private const int Day = ScheduleHorizon.MinutesPerDay;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly int[] Portions = [4, 6, 8, 12, 16, 20, 24, 28, 32, 40, 52, 64, 80];

    // Разделяем целые сценарии. Окна и состояния одного сценария не переходят между выборками.
    public static int Build(string path, int train, int validation, int test)
    {
        if (train < 1 || validation < 1 || test < 1 || new[] { train, validation, test }.Any(count => count > 9000))
            throw new ArgumentOutOfRangeException(nameof(train), "Размер каждого раздела должен быть от 1 до 9000.");
        var splits = new[] { ("train", 11_000, train), ("validation", 23_000, validation), ("test", 72_000, test) };
        using var writer = new StreamWriter(path);
        writer.WriteLine(JsonSerializer.Serialize(new { features = PartialPlan.FeatureNames }, Json));
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6) };
        foreach (var (split, origin, count) in splits)
        {
            var batches = new List<DataRow>[count];
            var completed = 0;
            var timer = Stopwatch.StartNew();
            Parallel.For(0, count, parallel, index =>
            {
                batches[index] = Explore(origin + index, split);
                var examined = Interlocked.Increment(ref completed);
                if (examined % 12 == 0)
                    Console.Error.WriteLine($"{split}: {examined}/{count} ({timer.Elapsed.TotalSeconds:F0} с)");
            });
            foreach (var row in batches.SelectMany(rows => rows))
                writer.WriteLine(JsonSerializer.Serialize(row, Json));
            Console.Error.WriteLine($"{split}: {count} сценариев, {batches.Sum(rows => rows.Count)} состояний, {timer.Elapsed.TotalSeconds:F1} с.");
        }
        return 0;
    }

    // Воспроизводим разные профили нагрузки, дедлайнов и доступности кухни.
    private static Scenario MakeScenario(int seed)
    {
        var random = new Random(seed);
        var count = seed % 9 == 0 ? random.Next(10, 15) : random.Next(4, 10);
        var cooks = random.Next(1, 4);
        var burners = random.Next(2, 5);
        var firstShift = random.Next(8, 11) * 60;
        var duration = random.Next(7, 10) * 60;
        var shifts = Enumerable.Range(0, 40).SelectMany(day =>
        {
            var from = day * Day + firstShift;
            var end = from + duration;
            return seed % 5 == 0
                ? new[] { new CapacityPeriod(from, from + 210, cooks), new CapacityPeriod(from + 240, end, cooks) }
                : [new(from, end, cooks)];
        }).ToArray();
        Resource[] resources =
        [
            new("cooks", "Повара", shifts, "cook"),
            new("burners", "Конфорки", [new(0, 40 * Day, burners)], "burner")
        ];
        var orders = Enumerable.Range(0, count).Select(index =>
        {
            var profile = seed % 6;
            var day = profile == 5 || (profile == 4 && index >= count / 2) ? 1 : 0;
            var firstHour = profile is 0 or 4 ? 10 : 11;
            var lastHour = profile is 0 or 1 ? 13 : 16;
            var deadline = Start.AddDays(day).ToDateTime(new TimeOnly(random.Next(firstHour, lastHour), random.Next(0, 4) * 15));
            var portions = Portions[random.Next(Portions.Length)];
            return new Order((101 + index).ToString(), portions, random.Next(1, count + 1), deadline);
        }).ToArray();
        return new(seed, orders, resources);
    }

    // Из каждого состояния пробуем несколько кандидатов, оценивая полные планы.
    private static List<DataRow> Explore(int seed, string split)
    {
        var scenario = MakeScenario(seed);
        var state = new PartialPlan(OperationGraph.Build(scenario.Orders, scenario.Resources), scenario.Resources, Start);
        var random = new Random(seed + 534_298);
        var stride = Math.Max(1, state.UnplacedOperationCount / 13);
        var rows = new List<DataRow>();
        var step = 0;
        var prioritizeIdle = seed % 2 == 0;
        while (state.UnplacedOperationCount > 0)
        {
            var candidates = state.BuildStartVariants(state.GetReadyOperations());
            var byDeadline = ChooseRule(candidates, prioritizeIdle: false);
            var byIdle = ChooseRule(candidates, prioritizeIdle: true);
            var next = prioritizeIdle ? byIdle : byDeadline;
            if (candidates.Count > 1 && (step < 3 || step % stride == 0))
            {
                var sample = new List<OperationCandidate> { byDeadline };
                if (byIdle != byDeadline)
                    sample.Add(byIdle);
                sample.AddRange(candidates.Where(candidate => candidate != byDeadline && candidate != byIdle)
                    .OrderBy(_ => random.Next()).Take(8 - sample.Count));
                var lateCosts = new double[sample.Count];
                var idleCosts = new double[sample.Count];
                for (var index = 0; index < sample.Count; index++)
                {
                    var branch = state.Clone();
                    branch.PlaceInFreeWindow(sample[index]);
                    var deadlinePlan = Complete(branch.Clone(), scenario, prioritizeIdle: false);
                    var idlePlan = Complete(branch, scenario, prioritizeIdle: true);
                    lateCosts[index] = Math.Min(Cost(deadlinePlan, prioritizeIdle: false), Cost(idlePlan, prioritizeIdle: false));
                    idleCosts[index] = Math.Min(Cost(deadlinePlan, prioritizeIdle: true), Cost(idlePlan, prioritizeIdle: true));
                }
                rows.Add(new(split, seed, step, sample.Select(candidate => candidate.Features).ToArray(), lateCosts, idleCosts));
                var costs = prioritizeIdle ? idleCosts : lateCosts;
                next = sample[Array.IndexOf(costs, costs.Min())];
            }
            if (random.Next(7) == 0)
                next = candidates[random.Next(candidates.Count)];
            state.PlaceInFreeWindow(next);
            step++;
        }
        return rows;
    }

    // Достраиваем допустимый график одним из двух эвристических правил.
    private static Measurements Complete(PartialPlan state, Scenario scenario, bool prioritizeIdle)
    {
        while (state.UnplacedOperationCount > 0)
            state.PlaceInFreeWindow(ChooseRule(state.BuildStartVariants(state.GetReadyOperations()), prioritizeIdle));
        return Measure(state.GetPlan(), scenario, measureStandIdle: false);
    }

    private static OperationCandidate ChooseRule(List<OperationCandidate> candidates, bool prioritizeIdle)
    {
        var selected = candidates[0];
        var best = double.PositiveInfinity;
        foreach (var candidate in candidates)
        {
            var estimate = candidate.Start + candidate.CriticalPathMinutes;
            var slack = candidate.DeadlineMinutes is { } deadline ? deadline - estimate : 720;
            var lateRisk = Math.Max(0, -slack);
            var wait = candidate.Start - candidate.EarliestStart;
            var cost = prioritizeIdle
                ? 0.25 * candidate.Start + 0.7 * wait + 1.8 * candidate.ResourceIdleDelta + 0.4 * candidate.Placement.IdleDelta
                    + (candidate.Placement.CreatesIsland ? 20 : 0) + (candidate.Placement.OpensDay ? 10 : 0)
                    + 0.35 * lateRisk - 0.20 * candidate.CriticalPathMinutes
                : 0.33 * candidate.Start + 1.8 * wait + 0.75 * Math.Clamp(slack, -120, 360)
                    + 1.15 * lateRisk - 0.9 * candidate.CriticalPathMinutes;
            if (cost < best)
            {
                selected = candidate;
                best = cost;
            }
        }
        return selected;
    }

    // Для просрочек главный критерий — число заказов. У простоя есть штраф за просрочки и длинный план.
    private static double Cost(Measurements result, bool prioritizeIdle) => prioritizeIdle
        ? result.Idle + 32 * result.LateOrders + 0.08 * result.LateMinutes + 0.32 * result.Finish
        : 40_000.0 * result.LateOrders
            + Math.Min(39_999, 5 * result.LateMinutes + 0.15 * result.Idle + 0.035 * result.Finish);
    // Отдельно проверяем ограничения на целой выборке, включая каждый ресурсный интервал.
    private static void Verify(IReadOnlyList<Operation> plan, Scenario scenario)
    {
        var indexed = plan.ToDictionary(operation => operation.Id);
        var expected = scenario.Orders.SelectMany(order =>
        {
            var recipe = BorschtTechnology.Build(order, scenario.Resources).ToArray();
            var ids = recipe.Select((step, index) => (step.Key, Id: $"{order.Id}:{index + 1}"))
                .ToDictionary(pair => pair.Key, pair => pair.Id);
            return recipe.Select(step => (Id: ids[step.Key], Step: step, Dependencies: step.Predecessors.Select(key => ids[key])));
        }).ToArray();
        if (indexed.Count != expected.Length)
            throw new InvalidOperationException("План содержит не все операции рецепта.");
        foreach (var item in expected)
        {
            var operation = indexed[item.Id];
            if (!item.Step.AllowedResources.Contains(operation.Resource) || operation.Duration != item.Step.Duration
                || !(operation.Predecessors ?? []).SequenceEqual(item.Dependencies)
                || item.Dependencies.Any(id => indexed[id].End > operation.Start))
                throw new InvalidOperationException($"Нарушена технология операции {item.Id}.");
        }
        foreach (var resource in scenario.Resources)
        {
            var jobs = plan.Where(operation => operation.Resource == resource.Id).ToArray();
            var boundaries = jobs.SelectMany(operation => new[] { operation.Start, operation.End })
                .Concat(resource.Periods.SelectMany(period => new[] { period.Start, period.End })).Distinct();
            foreach (var minute in boundaries)
            {
                var available = resource.Periods.Where(period => period.Start <= minute && minute < period.End)
                    .Sum(period => period.Capacity);
                if (jobs.Count(op => op.Start <= minute && minute < op.End) > available)
                    throw new InvalidOperationException($"Перегрузка ресурса {resource.Id} в минуту {minute}.");
            }
        }
    }

    // Вычисляем тот же ресурсный простой, который показывается на стенде.
    private static Measurements Measure(IReadOnlyList<Operation> plan, Scenario scenario, bool measureStandIdle)
    {
        var operations = plan.ToLookup(operation => operation.Order);
        var outcomes = scenario.Orders.Select(order =>
        {
            var steps = operations[order.Id];
            var finish = steps.Max(operation => operation.End);
            var started = steps.Min(operation => operation.Start);
            var deadline = order.Deadline is { } time ? (int)(time - Start.ToDateTime(TimeOnly.MinValue)).TotalMinutes : finish;
            return (finish, wip: finish - started, late: Math.Max(0, finish - deadline), early: Math.Max(0, deadline - finish));
        }).ToArray();
        var idle = IdleTime.Measure(plan, scenario.Resources, out var capacity);
        if (measureStandIdle)
        {
            var horizon = scenario.Resources.Max(resource => resource.Periods.Max(period => period.End));
            var measured = scenario.Resources.Select(resource =>
                ScheduleMetrics.Measure(resource, plan.Where(operation => operation.Resource == resource.Id), horizon)).ToArray();
            if (idle != measured.Sum(usage => usage.IdleCapacityMinutes) || capacity != measured.Sum(usage => usage.TotalCapacityMinutes))
                throw new InvalidOperationException("Подсчёт простоя не совпал со стендом.");
        }
        return new(scenario.Orders.Length, plan.Count, outcomes.Count(order => order.late > 0),
            outcomes.Sum(order => order.late), outcomes.Average(order => order.finish),
            outcomes.Max(order => order.finish), outcomes.Average(order => order.early),
            outcomes.Average(order => order.wip), idle, capacity == 0 ? 0 : 100.0 * idle / capacity);
    }
    // Сравниваем обе модели, исходную сеть и два ручных правила на одних заказах.
    public static int Evaluate(string models, string output, int scenarios, int firstSeed = 72_000, bool showcase = false)
    {
        using var lateness = NeuralNetwork.Load(Path.GetFullPath(Path.Combine(models, "lateness.onnx")));
        using var idle = NeuralNetwork.Load(Path.GetFullPath(Path.Combine(models, "idle.onnx")));
        using var initial = NeuralNetwork.Load(Path.GetFullPath(Path.Combine(models, "initial.onnx")));
        var reports = new List<object>();
        for (var index = 0; index < scenarios; index++)
        {
            var scenario = MakeScenario(firstSeed + index);
            if (showcase)
                scenario = scenario with { Resources = new GenerateResources().Generate().ToArray() };
            var first = Run(scenario, lateness);
            var second = Run(scenario, idle);
            var untrained = Run(scenario, initial);
            var deadlineRule = Run(scenario, null);
            var idleRule = Run(scenario, null, prioritizeIdle: true);
            var difference = first.Choices.Zip(second.Choices)
                .FirstOrDefault(pair => pair.First.OperationId != pair.Second.OperationId || pair.First.NotBefore != pair.Second.NotBefore);
            reports.Add(new
            {
                scenario.Seed, scenario.Orders, scenario.Resources,
                lateness = first.Metrics, idle = second.Metrics, initial = untrained.Metrics,
                manualDeadline = deadlineRule.Metrics, manualIdle = idleRule.Metrics,
                latenessCost = Cost(first.Metrics, prioritizeIdle: false), idleCost = Cost(second.Metrics, prioritizeIdle: true),
                initialLatenessCost = Cost(untrained.Metrics, prioritizeIdle: false), initialIdleCost = Cost(untrained.Metrics, prioritizeIdle: true),
                manualLatenessCost = Cost(deadlineRule.Metrics, prioritizeIdle: false), manualIdleCost = Cost(idleRule.Metrics, prioritizeIdle: true),
                latenessDecisions = first.Choices, idleDecisions = second.Choices,
                difference = new { lateness = difference.First, idle = difference.Second }
            });
        }
        File.WriteAllText(output, JsonSerializer.Serialize(reports, Json));
        return 0;
    }

    private static (Measurements Metrics, PlacementDecision[] Choices) Run(Scenario scenario, NeuralNetwork? network, bool prioritizeIdle = false)
    {
        var state = new PartialPlan(OperationGraph.Build(scenario.Orders, scenario.Resources), scenario.Resources, Start);
        var decisions = new List<PlacementDecision>();
        while (state.UnplacedOperationCount > 0)
        {
            var candidates = state.BuildStartVariants(state.GetReadyOperations());
            var scores = network?.ScoreCandidates(candidates);
            var position = scores is null ? -1 : Array.IndexOf(scores, scores.Max());
            var candidate = position < 0 ? ChooseRule(candidates, prioritizeIdle) : candidates[position];

            var verifyIdleDelta = decisions.Count is 0 or 7 or 20;
            var before = verifyIdleDelta ? IdleTime.Measure(state.GetPlan(), scenario.Resources, out _) : 0;
            state.PlaceInFreeWindow(candidate);
            if (verifyIdleDelta && IdleTime.Measure(state.GetPlan(), scenario.Resources, out _) - before != candidate.ResourceIdleDelta)
                throw new InvalidOperationException("Оценка прироста простоя при размещении не совпала с расчётом плана.");
            decisions.Add(new(decisions.Count + 1, candidate.OperationId, candidate.Resource, candidate.NotBefore, candidate.Start,
                scores is null ? 0 : scores[position]));
        }
        var plan = state.GetAlignedPlan();
        if (!plan.SequenceEqual(state.GetPlan()))
            throw new InvalidOperationException("Полное выравнивание изменило уже выровненный план.");
        Verify(plan, scenario);
        return (Measure(plan, scenario, measureStandIdle: true), decisions.ToArray());
    }
    // Выводим оценки C# на сохранённых признаках для численной сверки с Python.
    public static int Scores(string model, string dataset)
    {
        using var network = NeuralNetwork.Load(Path.GetFullPath(model));
        var features = File.ReadLines(dataset).Skip(1).Take(24)
            .SelectMany(line => JsonSerializer.Deserialize<DataRow>(line, Json)!.Choices).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(network.ScoreBatch(features.Length, index => features[index]), Json));
        return 0;
    }

    private sealed record PlacementDecision(int Step, string OperationId, string Resource, int NotBefore, int Start, float Score);
    private sealed record Scenario(int Seed, Order[] Orders, Resource[] Resources);
    private sealed record DataRow(string Split, int Seed, int Step, float[][] Choices, double[] Lateness, double[] Idle);
    private sealed record Measurements(int Orders, int Operations, int LateOrders, int LateMinutes,
        double AverageCompletion, int Finish, double AverageEarly, double AverageWip, long Idle, double IdlePercentage);
}
