using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace DevFest.Scheduling.Engine;

public sealed record ScheduleSnapshot(long Revision, IReadOnlyList<Operation> Operations);
public sealed record SourceSnapshot(long Revision, IReadOnlyDictionary<string, string> Modules);
public sealed record SourceSaveResult(SourceSnapshot? Snapshot, string[] Diagnostics)
{
    public bool Saved => Snapshot is not null;
}

public sealed class ScheduleWorkspace
{
    private const int LastMinute = 24 * 60;
    private readonly Lock gate = new();
    private readonly string connectionString;
    private WorkspaceState state;
    private CompiledModules active;

    public ScheduleWorkspace(IWebHostEnvironment environment, IConfiguration configuration)
    {
        var path = Path.GetFullPath(configuration["Scheduling:Database"] ?? "App_Data/demo.sqlite",
            environment.ContentRootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS workspace (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                version INTEGER NOT NULL,
                payload TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();

        command.CommandText = "SELECT payload FROM workspace WHERE id = 1";
        var payload = command.ExecuteScalar() as string;
        var saved = payload is null ? null : JsonSerializer.Deserialize<WorkspaceState>(payload)
            ?? throw new InvalidDataException("Не удалось прочитать состояние демо.");
        var sources = saved?.Sources ?? LoadDefaults();
        var (assembly, diagnostics) = ModuleCompiler.Compile(sources);
        active = assembly ?? throw new InvalidDataException(
            $"Не удалось загрузить рабочие модули. {string.Join(Environment.NewLine, diagnostics)}");

        state = saved ?? new(0, 0, 0, Validate(active.Generate()), sources);
        if (saved is null)
        {
            command.CommandText = "INSERT INTO workspace VALUES (1, 0, $payload)";
            command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(state));
            command.ExecuteNonQuery();
        }
    }

    public ScheduleSnapshot ReadPlan()
    {
        lock (gate)
            return Snapshot();
    }

    public SourceSnapshot ReadSources()
    {
        lock (gate)
            return SourceView();
    }

    public SourceSaveResult SaveSource(string name, string source, long revision, bool add = false)
    {
        lock (gate)
        {
            if (revision != state.SourceRevision)
                return new(null, ["Модули изменены в другой вкладке. Скопируйте черновик и обновите страницу."]);
            if (!Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,39}\.cs\z") || source.Length > 100_000)
                return new(null, ["Имя должно иметь вид Helper.cs. Размер исходника — до 100 000 символов."]);
            if (add && state.Sources.Keys.Contains(name, StringComparer.OrdinalIgnoreCase))
                return new(null, ["Модуль с таким именем уже есть."]);
            if (!add && !state.Sources.ContainsKey(name))
                return new(null, ["Модуль не найден."]);

            var sources = new Dictionary<string, string>(state.Sources) { [name] = source };
            var (assembly, diagnostics) = ModuleCompiler.Compile(sources);
            if (assembly is null)
                return new(null, diagnostics);

            try
            {
                Commit(state with { Sources = sources, SourceRevision = state.SourceRevision + 1 });
            }
            catch
            {
                assembly.Unload();
                throw;
            }

            var previous = active;
            active = assembly;
            previous.Unload();
            return new(SourceView(), diagnostics);
        }
    }

    public ScheduleSnapshot Clear(long revision) => ChangePlan(revision, _ => []);
    public ScheduleSnapshot Generate(long revision) => ChangePlan(revision, _ => active.Generate());
    public ScheduleSnapshot Align(long revision) => ChangePlan(revision, plan => active.Align(plan));

    public ScheduleSnapshot Edit(long revision, string id, string resource, int start, int duration) =>
        ChangePlan(revision, plan =>
        {
            if (!plan.Any(operation => operation.Id == id))
                throw new InvalidOperationException("Операция больше не существует.");
            if (!plan.Any(operation => operation.Resource == resource))
                throw new InvalidOperationException("Ресурс не найден.");

            return plan.Select(operation => operation.Id == id
                ? operation with { Resource = resource, Start = start, Duration = duration }
                : operation).ToArray();
        });

    private ScheduleSnapshot ChangePlan(long revision,
        Func<IReadOnlyList<Operation>, IReadOnlyList<Operation>> change)
    {
        lock (gate)
        {
            if (revision != state.PlanRevision)
                throw new InvalidOperationException("План уже изменён в другой вкладке. Показан свежий план.");

            var next = Validate(change(state.Plan.ToArray()));
            Commit(state with { Plan = next, PlanRevision = state.PlanRevision + 1 });
            return Snapshot();
        }
    }

    private SourceSnapshot SourceView() => new(state.SourceRevision, new Dictionary<string, string>(state.Sources));

    private ScheduleSnapshot Snapshot() => new(state.PlanRevision, state.Plan.ToArray());

    private static Operation[] Validate(IReadOnlyList<Operation>? candidate)
    {
        if (candidate is null || candidate.Count > 150)
            throw new InvalidOperationException("Модуль должен вернуть список из 0–150 операций.");

        var plan = candidate.ToArray();
        foreach (var item in plan)
        {
            if (item is null || !ValidLabel(item.Id) || !ValidLabel(item.Order) ||
                !ValidLabel(item.Name) || !ValidLabel(item.Resource) || item.Step < 1)
                throw new InvalidOperationException("У операции должны быть ID, заказ, шаг, название и ресурс.");
            if (item.Start is < 0 or >= LastMinute || item.Duration < 1 ||
                item.Duration > LastMinute - item.Start)
                throw new InvalidOperationException("Операция должна длиться хотя бы минуту и помещаться в первые 24 часа.");
        }

        if (plan.Select(item => item.Id).Distinct().Count() != plan.Length)
            throw new InvalidOperationException("Идентификаторы операций должны быть уникальными.");

        foreach (var resource in plan.GroupBy(item => item.Resource))
        {
            Operation? previous = null;
            foreach (var item in resource.OrderBy(item => item.Start))
            {
                if (previous is not null && previous.End > item.Start)
                    throw new InvalidOperationException($"Ресурс «{resource.Key}» занят: «{previous.Name}» пересекается с «{item.Name}».");
                previous = item;
            }
        }

        foreach (var order in plan.GroupBy(item => item.Order))
        {
            Operation? previous = null;
            foreach (var item in order.OrderBy(item => item.Step))
            {
                if (previous is not null && (previous.Step == item.Step || previous.End > item.Start))
                    throw new InvalidOperationException($"Нарушен порядок шагов заказа «{order.Key}».");
                previous = item;
            }
        }

        return plan;
    }

    private static bool ValidLabel(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 80;

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private void Commit(WorkspaceState next)
    {
        next = next with { Version = state.Version + 1 };
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE workspace SET version = $next, payload = $payload
            WHERE id = 1 AND version = $previous
            """;
        command.Parameters.AddWithValue("$next", next.Version);
        command.Parameters.AddWithValue("$previous", state.Version);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(next));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("База изменена другим процессом. Перезапустите демо с отдельной базой.");

        state = next;
    }

    private static Dictionary<string, string> LoadDefaults()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return new[] { "AlignOrders.cs", "GenerateOperations.cs" }.ToDictionary(name => name, name =>
        {
            using var stream = assembly.GetManifestResourceStream($"Defaults.{name}")!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        });
    }

    private sealed record WorkspaceState(long Version, long PlanRevision, long SourceRevision,
        Operation[] Plan, Dictionary<string, string> Sources);
}
