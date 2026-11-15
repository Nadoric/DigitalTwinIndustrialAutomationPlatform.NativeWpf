"""生成小型 ONNX 测试网络，覆盖不同 YOLO 输出格式，不需要真实相机。"""

from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper


def save_model(directory, name, outputs):
    nodes = [helper.make_node("GlobalAveragePool", ["images"], ["average"])]
    initializers = []
    graph_outputs = []
    for index, data in enumerate(outputs):
        prefix = f"head{index}"
        initializers.extend([
            numpy_helper.from_array(np.zeros((data.size, 3, 1, 1), np.float32), f"{prefix}_weight"),
            numpy_helper.from_array(data.flatten(), f"{prefix}_bias"),
            numpy_helper.from_array(np.array(data.shape, np.int64), f"{prefix}_shape"),
        ])
        nodes.append(helper.make_node(
            "Conv", ["average", f"{prefix}_weight", f"{prefix}_bias"], [f"{prefix}_conv"],
            kernel_shape=[1, 1],
        ))
        nodes.append(helper.make_node(
            "Reshape", [f"{prefix}_conv", f"{prefix}_shape"], [prefix],
        ))
        graph_outputs.append(helper.make_tensor_value_info(prefix, TensorProto.FLOAT, data.shape))
    graph = helper.make_graph(
        nodes, name,
        [helper.make_tensor_value_info("images", TensorProto.FLOAT, [1, 3, 32, 32])],
        graph_outputs, initializers,
    )
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 12)], ir_version=7)
    onnx.checker.check_model(model)
    onnx.save(model, directory / f"{name}.onnx")


def main():
    directory = Path(__file__).resolve().parents[1] / "tests" / "YoloFixtures"
    directory.mkdir(parents=True, exist_ok=True)
    grid = np.zeros((1, 6, 12), np.float32)
    grid[0, :4, :3] = np.array([[16], [16], [16], [16]])
    grid[0, 4, :2] = [0.9, 0.8]
    grid[0, 5, 2] = 0.85
    save_model(directory, "grid", [grid])
    end2end = np.zeros((1, 12, 6), np.float32)
    end2end[0, 0] = [8, 8, 24, 24, 0.9, 0]
    end2end[0, 1] = [8, 8, 24, 24, 0.95, 1]
    save_model(directory, "end2end", [end2end])
    pose = np.zeros((1, 8, 12), np.float32)
    pose[0, :, 0] = [16, 16, 16, 16, 0.9, 16, 16, 0.9]
    save_model(directory, "pose", [pose])
    obb = np.zeros((1, 6, 12), np.float32)
    obb[0, :, 0] = [16, 16, 16, 16, 0.9, 0.5]
    save_model(directory, "obb", [obb])
    segment = np.zeros((1, 6, 12), np.float32)
    segment[0, :, 0] = [16, 16, 16, 16, 0.9, 10]
    save_model(directory, "segment", [segment, np.ones((1, 1, 8, 8), np.float32)])
    save_model(directory, "classify", [np.array([[0.1, 0.9]], np.float32)])
    semantic = np.zeros((1, 2, 8, 8), np.float32)
    semantic[0, 1, 4:, :] = 1
    save_model(directory, "semantic", [semantic])
    save_model(directory, "invalid", [np.zeros((1, 1, 1), np.float32)])
    save_model(directory, "invalid-segment", [grid, np.ones((1, 32, 8, 8), np.float32)])
    (directory / "labels.txt").write_text('产品"A\\B\n产品乙\n', encoding="utf-8")


if __name__ == "__main__":
    main()
