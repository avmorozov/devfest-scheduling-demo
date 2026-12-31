#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using DevFest.Scheduling;
using Microsoft.ML.OnnxRuntime;

namespace DemoModules;

public sealed class GenerateOperations : IOperationGenerator
{
    private const string ModelFile = "Models/lateness.onnx";

    // Строим план, выбирая следующее размещение по оценкам нейросети.
    public IReadOnlyList<Operation> Generate(IReadOnlyList<Order> orders, IReadOnlyList<Resource> resources)
    {
        // Из технологии получаем операции и связи. Времена и места ещё не назначены.
        var graph = OperationGraph.Build(orders, resources);
        // Готовим пустой план и очереди на местах ресурсов.
        var partialPlan = new PartialPlan(graph, resources, new GenerateResources().StartDate);

        // Открываем выбранную модель на всё построение.
        using var network = NeuralNetwork.Load(ModelFile);

        while (partialPlan.UnplacedOperationCount > 0)
        {
            // Берём операции, чьи предшественники уже стоят в плане.
            var readyOperations = partialPlan.GetReadyOperations();
            var startVariants = partialPlan.BuildStartVariants(readyOperations);

            // Сеть оценивает каждое допустимое окно. Выбираем наибольшую оценку.
            var scores = network.ScoreCandidates(startVariants);
            var chosen = BestVariantIndex(scores);
            var placement = startVariants[chosen];

            // Вставляем в свободное окно. Старты уже размещённых операций сохраняются.
            partialPlan.PlaceInFreeWindow(placement);
        }

        // Проверяем весь граф одним выравниванием, затем отдаём готовый план стенду.
        return partialPlan.GetAlignedPlan();
    }

    // Берём индекс наибольшей оценки. При равенстве оставляем первый вариант.
    private static int BestVariantIndex(float[] scores)
    {
        if (scores.Length == 0)
            throw new InvalidOperationException("Для оставшихся операций не хватает доступных окон в календаре ресурсов.");

        var best = 0;
        for (var index = 1; index < scores.Length; index++)
        {
            if (scores[index] > scores[best])
                best = index;
        }
        return best;
    }
}

internal sealed class NeuralNetwork : IDisposable
{
    private const string InputName = "features";
    private const string OutputName = "scores";
    private const string FeatureNamesKey = "feature_names";
    private readonly InferenceSession session;
    private readonly string modelPath;

    // Возвращаем по одной оценке на вариант размещения в том же порядке.
    public float[] ScoreCandidates(IReadOnlyList<OperationCandidate> candidates) =>
        ScoreBatch(candidates.Count, index => candidates[index].Features);

    // Передаём все кандидаты за один вызов. Нормализация признаков входит в саму модель.
    internal float[] ScoreBatch(int count, Func<int, float[]> featuresAt)
    {
        if (count == 0)
            return [];

        var width = PartialPlan.FeatureNames.Length;
        var features = new float[checked(count * width)];
        for (var index = 0; index < count; index++)
        {
            var row = featuresAt(index);
            if (row.Length != width)
                throw new InvalidOperationException($"Для оценки кандидата нужно {width} признаков. Получено {row.Length}.");
            row.CopyTo(features, index * width);
        }

        var scores = new float[count];
        try
        {
            using var input = OrtValue.CreateTensorValueFromMemory(features, [count, width]);
            using var output = OrtValue.CreateTensorValueFromMemory(scores, [count, 1]);
            using var options = new RunOptions();
            session.Run(options, session.InputNames, [input], session.OutputNames, [output]);
        }
        catch (OnnxRuntimeException error)
        {
            throw new InvalidOperationException($"Модель ONNX «{modelPath}» не смогла оценить кандидатов. {error.Message}", error);
        }

        if (Array.Exists(scores, score => !float.IsFinite(score)))
            throw new InvalidOperationException($"Модель ONNX «{modelPath}» вернула недопустимую оценку кандидата.");
        return scores;
    }

    // Открываем модель и проверяем входы один раз за построение плана.
    public static NeuralNetwork Load(string modelFile)
    {
        var path = ResolvePath(modelFile);
        try
        {
            using var options = new SessionOptions { IntraOpNumThreads = 1 };
            var session = new InferenceSession(path, options);
            try
            {
                ValidateModel(session);
                return new(session, path);
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }
        catch (Exception error) when (error is OnnxRuntimeException or IOException or UnauthorizedAccessException
            or JsonException or InvalidOperationException or TypeInitializationException or DllNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException($"Не удалось открыть модель ONNX «{modelFile}» ({path}). {error.GetBaseException().Message}", error);
        }
    }

    // Сохраняем открытую сессию ONNX и путь к модели для сообщений об ошибках.
    private NeuralNetwork(InferenceSession session, string modelPath)
    {
        this.session = session;
        this.modelPath = modelPath;
    }

    // В контейнере модели живут рядом с базой сохранённых наборов. Локально берём файлы кейса.
    private static string ResolvePath(string modelFile)
    {
        if (Path.IsPathRooted(modelFile))
            return Path.GetFullPath(modelFile);
        var modelRoot = Environment.GetEnvironmentVariable("DEVFEST_POLICY_ROOT");
        if (!string.IsNullOrWhiteSpace(modelRoot))
            return Path.GetFullPath(Path.Combine(modelRoot, modelFile));
        var database = Environment.GetEnvironmentVariable("Scheduling__ScriptSets");
        if (!string.IsNullOrWhiteSpace(database))
            return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(database))!, modelFile);
        foreach (var origin in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(origin); directory is not null; directory = directory.Parent)
            {
                var local = Path.Combine(directory.FullName, "Cases", "Learned", modelFile);
                if (File.Exists(local))
                    return local;
            }
        }
        return Path.GetFullPath(Path.Combine("Cases", "Learned", modelFile));
    }

    // Сверяем порядок признаков и размеры входа и выхода с контрактом планировщика.
    private static void ValidateModel(InferenceSession session)
    {
        var expected = PartialPlan.FeatureNames;
        if (!session.ModelMetadata.CustomMetadataMap.TryGetValue(FeatureNamesKey, out var metadata)
            || JsonSerializer.Deserialize<string[]>(metadata) is not { } names || !names.SequenceEqual(expected))
            throw new InvalidOperationException("Порядок признаков модели ONNX отличается от планировщика.");

        ValidateTensor(session.InputMetadata, InputName, expected.Length);
        ValidateTensor(session.OutputMetadata, OutputName, 1);
    }

    // Проверяем имя, тип и ширину тензора с произвольным размером пакета.
    private static void ValidateTensor(IReadOnlyDictionary<string, NodeMetadata> metadata, string name, int width)
    {
        if (metadata.Count != 1 || !metadata.TryGetValue(name, out var node) || !node.IsTensor
            || node.ElementType != typeof(float) || node.Dimensions is not [-1, var columns] || columns != width)
            throw new InvalidOperationException($"Модель ONNX должна содержать тензор «{name}» типа float32 и формы [N, {width}].");
    }

    // Освобождаем сессию ONNX после построения плана.
    public void Dispose() => session.Dispose();
}
