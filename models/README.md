# YOLO 模型

随项目提供 `yolo26n.onnx` 和 `yolo26n.names.txt`，可直接运行 CPU 检测。

- 原始权重：Ultralytics 官方 `ultralytics/assets` 的 v8.4.0 发布，`yolo26n.pt`。
- 导出源码：`D:\YOLO\ultralytics`，提交 `8abc86a9beedc03dd324c7e60bf184a11655c2f2`。
- 导出参数：FP32、640×640、batch=1、opset=12、dynamic=False、simplify=False、nms=None。
- 输出：`[1, 84, 8400]` 网格检测，COCO 80 类，按类执行 NMS。
- 权重及相关代码遵循 Ultralytics AGPL-3.0 / 商业许可条款，许可副本在
  `Native/third_party/ultralytics/LICENSE`。

在“图像处理 → YOLO 模型与参数”中可选择自己的 ONNX 模型。边长必须与导出尺寸一致。
类别表为 UTF-8 文本，每行一个类别，行号从零开始对应类别编号。自定义模型应使用自己的类别表。
旧版网格姿态或旋转框模型需要明确选择任务。仅支持单批次方形 FP32 模型；不直接加载 `.pt`。

普通编译和运行不需要 Python，也不依赖 `D:\YOLO`。需要重新导出时使用
`tools/export_yolo.py`；导出依赖与完整流程见 `docs/YOLO.md`。
