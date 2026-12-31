"""Обучает две сети ранжирования вариантов размещения по результатам полных достроек C#."""
import argparse
import json
import os
from pathlib import Path

os.environ["OPENBLAS_NUM_THREADS"] = "1"
import numpy as np


def load_dataset(path):
    with path.open(encoding="utf-8") as reader:
        features = json.loads(next(reader))["features"]
        rows = [json.loads(line) for line in reader]
    splits = {name: [row for row in rows if row["split"] == name]
              for name in ("train", "validation", "test")}
    seeds = [set(row["seed"] for row in split) for split in splits.values()]
    assert all(seeds) and not (seeds[0] & seeds[1] or seeds[0] & seeds[2] or seeds[1] & seeds[2])
    return features, splits


def pack(rows, objective, mean, scale):
    maximum = max(len(row["choices"]) for row in rows)
    inputs = np.zeros((len(rows), maximum, len(mean)), dtype=np.float32)
    targets = np.zeros((len(rows), maximum), dtype=np.float32)
    mask = np.zeros_like(targets, dtype=bool)
    costs = np.zeros_like(targets)
    for index, row in enumerate(rows):
        choices = np.asarray(row["choices"], dtype=np.float32)
        count = len(choices)
        inputs[index, :count] = np.clip((choices - mean) / scale, -8, 8)
        mask[index, :count] = True
        costs[index, :count] = row[objective]
        gaps = costs[index, :count] - np.min(costs[index, :count])
        # Почти равные полные планы дают близкие цели, большие проигрыши получают малый вес.
        different = gaps[gaps > 1e-5]
        temperature = max(2, np.median(different) * 0.28) if len(different) else 1
        target = np.exp(-gaps / temperature)
        targets[index, :count] = target / np.sum(target)
    return inputs, targets, mask, costs


def initialize(features, seed):
    random = np.random.default_rng(seed)
    widths = [features, 48, 24, 1]
    parameters = []
    for before, after in zip(widths, widths[1:]):
        spread = np.sqrt(6 / (before + after))
        parameters += [random.uniform(-spread, spread, (before, after)).astype(np.float32),
                       np.zeros(after, dtype=np.float32)]
    return parameters


def predict(parameters, inputs):
    w1, b1, w2, b2, output, bias = parameters
    first = np.tanh(inputs @ w1 + b1)
    second = np.tanh(first @ w2 + b2)
    logits = (second @ output + bias)[..., 0]
    return logits, first, second


def regret(parameters, dataset):
    inputs, _, mask, costs = dataset
    scores, _, _ = predict(parameters, inputs)
    winners = np.argmax(np.where(mask, scores, -np.inf), axis=1)
    best = np.min(np.where(mask, costs, np.inf), axis=1)
    worst = np.max(np.where(mask, costs, -np.inf), axis=1)
    chosen = costs[np.arange(len(costs)), winners]
    return float(np.mean((chosen - best) / np.maximum(2, worst - best)))


def learn(initial, training, validation, epochs, seed, fixed_epoch=None, checkpoints=None):
    random = np.random.default_rng(seed)
    parameters = [value.copy() for value in initial]
    first_moment = [np.zeros_like(value) for value in parameters]
    second_moment = [np.zeros_like(value) for value in parameters]
    inputs, targets, mask, _ = training
    best = float("inf")
    best_epoch = 0
    iterations = 0
    for epoch in range(epochs):
        order = random.permutation(len(inputs))
        for indices in np.array_split(order, max(1, (len(order) + 63) // 64)):
            x = inputs[indices]
            predicted, first, second = predict(parameters, x)
            predicted = np.where(mask[indices], predicted, -1e9)
            probabilities = np.exp(predicted - predicted.max(axis=1, keepdims=True))
            probabilities /= probabilities.sum(axis=1, keepdims=True)
            d_output = ((probabilities - targets[indices]) / len(indices)).reshape(-1, 1)
            second = second.reshape(-1, second.shape[-1])
            first = first.reshape(-1, first.shape[-1])
            d_second = (d_output @ parameters[4].T) * (1 - second ** 2)
            d_first = (d_second @ parameters[2].T) * (1 - first ** 2)
            derivatives = [
                x.reshape(-1, x.shape[-1]).T @ d_first, d_first.sum(axis=0),
                first.T @ d_second, d_second.sum(axis=0),
                second.T @ d_output, d_output.sum(axis=0),
            ]
            iterations += 1
            rate = 0.0024 * (0.30 + 0.70 * (1 - epoch / epochs))
            for index, gradient in enumerate(derivatives):
                if index % 2 == 0:
                    gradient += 0.0001 * parameters[index]
                first_moment[index] *= 0.9
                first_moment[index] += 0.1 * gradient
                second_moment[index] *= 0.999
                second_moment[index] += 0.001 * gradient ** 2
                direction = first_moment[index] / (1 - 0.9 ** iterations)
                magnitude = np.sqrt(second_moment[index] / (1 - 0.999 ** iterations))
                parameters[index] -= rate * direction / (magnitude + 1e-8)

        # Эпоху выбираем только на validation. Тест открываем после обучения.
        if checkpoints is not None and epoch + 1 in (3, 6, 9, 12, 15, 18, 24, 36, 54, 90):
            checkpoints(epoch + 1, parameters)
        if fixed_epoch == epoch + 1:
            return parameters, fixed_epoch
        if epoch % 3 == 2 or epoch + 1 == epochs:
            error = regret(parameters, validation)
            if error < best:
                best = error
                best_epoch = epoch + 1
                checkpoint = [value.copy() for value in parameters]
    return checkpoint, best_epoch


def export(path, features, mean, scale, weights, metadata):
    result = dict(version=1, features=features, mean=mean.tolist(), scale=scale.tolist(), training=metadata)
    for index, name in enumerate(("hidden1", "hidden2", "output")):
        result[name] = dict(weights=weights[2 * index].T.tolist(), bias=weights[2 * index + 1].tolist())
    path.write_text(json.dumps(result, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")


def parity(path, dataset, reference):
    model = json.loads(path.read_text(encoding="utf-8"))
    with dataset.open(encoding="utf-8") as reader:
        next(reader)
        inputs = np.asarray([choice for _, line in zip(range(24), reader)
                             for choice in json.loads(line)["choices"]], dtype=np.float32)
    normalized = np.clip((inputs - np.asarray(model["mean"], dtype=np.float32))
                         / np.asarray(model["scale"], dtype=np.float32), -8, 8)
    parameters = []
    for key in ("hidden1", "hidden2", "output"):
        parameters += [np.asarray(model[key]["weights"], dtype=np.float32).T,
                       np.asarray(model[key]["bias"], dtype=np.float32)]
    predicted, _, _ = predict(parameters, normalized)
    expected = np.asarray(json.loads(reference.read_text(encoding="utf-8-sig")))
    np.testing.assert_allclose(predicted, expected, atol=2e-5, rtol=2e-5)
    print(f"{path.name}: {len(expected)} estimates, max error {np.max(np.abs(predicted - expected)):.3g}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dataset", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--epochs", type=int, default=150)
    parser.add_argument("--seed", type=int, default=5077)
    parser.add_argument("--compare-csharp", type=Path)
    parser.add_argument("--report-test", action="store_true")
    parser.add_argument("--lateness-epoch", type=int)
    parser.add_argument("--idle-epoch", type=int)
    parser.add_argument("--objective", choices=("lateness", "idle"))
    parser.add_argument("--checkpoints", action="store_true")
    options = parser.parse_args()
    if options.compare_csharp:
        parity(options.destination, options.dataset, options.compare_csharp)
        return

    fixed_epochs = {"lateness": options.lateness_epoch, "idle": options.idle_epoch}
    if options.epochs < 1 or any(e is not None and not 1 <= e <= options.epochs for e in fixed_epochs.values()):
        parser.error("Эпоха контрольной точки должна быть в пределах заданного числа эпох")
    features, splits = load_dataset(options.dataset)
    train_inputs = np.asarray([choice for row in splits["train"] for choice in row["choices"]], dtype=np.float32)
    mean = train_inputs.mean(axis=0)
    scale = np.maximum(0.001, train_inputs.std(axis=0))
    initial = initialize(len(features), options.seed)
    counts = {split: len(set(row["seed"] for row in rows)) for split, rows in splits.items()}
    metadata = {"scenarioCounts": counts, "seed": options.seed,
                "trainingStates": len(splits["train"]), "trainingCandidates": len(train_inputs)}
    options.destination.mkdir(parents=True, exist_ok=True)
    export(options.destination / "initial.json", features, mean, scale, initial, dict(metadata, epochs=0))
    for objective in ((options.objective,) if options.objective else ("lateness", "idle")):
        pools = {split: pack(rows, objective, mean, scale) for split, rows in splits.items()}
        def checkpoint(epoch, parameters):
            path = options.destination / f"{objective}-{epoch:03}.json"
            export(path, features, mean, scale, parameters, dict(metadata, objective=objective, epochs=epoch))

        trained, epoch = learn(initial, pools["train"], pools["validation"], options.epochs, options.seed + 1,
                               fixed_epochs[objective],
                               checkpoint if options.checkpoints else None)
        improvements = {split: {"initial": regret(initial, heldout), "trained": regret(trained, heldout)}
                        for split, heldout in pools.items() if split == "validation" or (split == "test" and options.report_test)}
        facts = dict(metadata, objective=objective, epochs=epoch,
                     normalizedCandidateRegret=improvements)
        export(options.destination / f"{objective}.json", features, mean, scale, trained, facts)
        print(objective, json.dumps(facts), flush=True)


if __name__ == "__main__":
    main()
