"""Экспортирует обученные веса и преобразование признаков в один ONNX-файл."""
import argparse
import json
from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper


def export(source, destination):
    model = json.loads(source.read_text(encoding="utf-8"))
    features = model["features"]

    def tensor(values, name):
        return numpy_helper.from_array(np.asarray(values, dtype=np.float32), name=name)

    constants = [
        tensor(model["mean"], "mean"), tensor(model["scale"], "scale"),
        tensor(-8, "min_value"), tensor(8, "max_value"),
    ]
    nodes = [
        helper.make_node("Sub", ["features", "mean"], ["centered"]),
        helper.make_node("Div", ["centered", "scale"], ["scaled"]),
        helper.make_node("Clip", ["scaled", "min_value", "max_value"], ["normalized"]),
    ]
    previous = "normalized"
    for name in ("hidden1", "hidden2", "output"):
        layer = model[name]
        constants.extend([tensor(layer["weights"], f"{name}_weight"), tensor(layer["bias"], f"{name}_bias")])
        linear = "scores" if name == "output" else f"{name}_linear"
        nodes.append(helper.make_node("Gemm", [previous, f"{name}_weight", f"{name}_bias"], [linear], transB=1))
        if name != "output":
            nodes.append(helper.make_node("Tanh", [linear], [name]))
        previous = name

    graph = helper.make_graph(
        nodes, "DevFestOperationRanking",
        [helper.make_tensor_value_info("features", TensorProto.FLOAT, ["candidates", len(features)])],
        [helper.make_tensor_value_info("scores", TensorProto.FLOAT, ["candidates", 1])],
        constants,
    )
    package = helper.make_model(graph, producer_name="DevFest",
                                opset_imports=[helper.make_operatorsetid("", 17)], ir_version=9)
    helper.set_model_props(package, {
        "feature_names": json.dumps(features, ensure_ascii=False, separators=(",", ":")),
        "training": json.dumps(model["training"], ensure_ascii=False, separators=(",", ":")),
    })
    onnx.checker.check_model(package, full_check=True)
    destination.parent.mkdir(parents=True, exist_ok=True)
    onnx.save(package, destination)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("weights", type=Path)
    parser.add_argument("model", type=Path)
    options = parser.parse_args()
    export(options.weights, options.model)


if __name__ == "__main__":
    main()
