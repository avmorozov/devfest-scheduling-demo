using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DevFest.Scheduling.Engine;

internal static class ModuleCompiler
{
    private static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Append(typeof(Operation).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
        .ToArray();

    public static (CompiledModules? Assembly, string[] Diagnostics) Compile(
        IReadOnlyDictionary<string, string> sources)
    {
        var trees = sources.Select(source => CSharpSyntaxTree.ParseText(source.Value, path: source.Key));
        var compilation = CSharpCompilation.Create("DevFest.Modules", trees, References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release));

        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        var diagnostics = result.Diagnostics
            .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning)
            .Select(diagnostic => diagnostic.ToString())
            .ToArray();

        if (!result.Success)
            return (null, diagnostics);

        image.Position = 0;
        var context = new AssemblyLoadContext("DevFest.Modules", isCollectible: true);
        try
        {
            var types = context.LoadFromStream(image).GetTypes();
            return (new(context, Bind<IResourceGenerator>(types), Bind<IOperationGenerator>(types),
                Bind<IOrderAligner>(types), BindOptional<IOrderGenerator>(types)), diagnostics);
        }
        catch (Exception exception) when (exception is ArgumentException or MissingMethodException
            or TypeLoadException or ReflectionTypeLoadException or BadImageFormatException or InvalidOperationException)
        {
            context.Unload();
            return (null, [.. diagnostics, exception.Message]);
        }
    }

    private static Func<T> Bind<T>(Type[] types) where T : class =>
        BindOptional<T>(types) ?? throw new InvalidOperationException(
            $"Для {typeof(T).Name} нужен один открытый класс. Найдено: 0.");

    private static Func<T>? BindOptional<T>(Type[] types) where T : class
    {
        var contract = typeof(T);
        var matches = types.Where(type => type.IsClass && type.IsPublic && !type.IsAbstract &&
            !type.ContainsGenericParameters && contract.IsAssignableFrom(type)).ToArray();
        if (matches.Length == 0)
            return null;
        if (matches.Length > 1)
            throw new InvalidOperationException(
                $"Для {contract.Name} нужен один открытый класс. Найдено: {matches.Length}.");

        var constructor = matches[0].GetConstructor(Type.EmptyTypes)
            ?? throw new MissingMethodException($"Классу {matches[0].Name} нужен открытый конструктор без параметров.");
        return () => (T)constructor.Invoke(null);
    }
}

internal sealed record CompiledModules(
    AssemblyLoadContext Context,
    Func<IResourceGenerator> CreateResourceGenerator,
    Func<IOperationGenerator> CreateOperationGenerator,
    Func<IOrderAligner> CreateAligner,
    Func<IOrderGenerator>? CreateOrderGenerator)
{
    public void Unload() => Context.Unload();
}
