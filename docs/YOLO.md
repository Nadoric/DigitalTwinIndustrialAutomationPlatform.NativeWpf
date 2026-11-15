# YOLO 接入与使用

本项目直接编译来自 `D:\YOLO\ultralytics\examples\cpp\OpenCV-DNN` 的 C++ 推理代码，
通过已有 OpenCV 5.0.0 和 C ABI 接入 WPF。源码、默认模型和类别表已复制到本项目，
普通构建、运行及发布不再依赖 `D:\YOLO`、Python 或 ONNX Runtime。

## 使用

1. 打开图片，或通过现有相机预览中的“采样”冻结一帧。
2. 点击图像工作区的“YOLO 识别”，或按 `Ctrl+Y`。
3. 标注图显示在原有预览区；“YOLO 结果”显示类别、置信度、坐标及旋转角。
4. “保存结果”保存标注图片；“图像处理 → 导出 YOLO 结果”导出 JSON。
5. 更换模型时点击“YOLO 参数”，选择模型、任务、输入尺寸、类别表及阈值。

默认 `models/yolo26n.onnx` 为官方 COCO 80 类通用检测模型，适合验证流程。
识别自己的工业产品需要对应训练模型和类别表。输入边长必须与 ONNX 导出尺寸相同。
类别表按索引逐行存储，支持 UTF-8 中文；图像中的文字由 OpenCV Hershey 字体绘制，
中文名称请在结果表和 JSON 中查看。类别表留空时采用 COCO 名称。

## 支持范围

- CPU、batch=1、固定方形 FP32 ONNX 模型。
- YOLO 网格检测输出和 YOLO26 端到端输出；前者按类别 NMS，后者保留模型已筛选结果。
- 实例分割、姿态、旋转框、分类和语义分割。默认附带检测模型，其余任务需选择相应模型。
- 自动判断常见输出形状；旧版网格姿态/旋转框模型应明确选择任务。
- 原图只读，灰度和 BGRA 输入在原生层转换为 BGR；模型通过字节加载，支持中文路径。
- JSON 包含来源、模型路径、参数、类别、置信度、边界框、角度与姿态关键点。
  实例/语义分割的像素掩膜保留在标注图中，当前 JSON 不包含掩膜数组。
- 检测框采用原图像素坐标并裁剪到图像范围；旋转框保留原始中心矩形与弧度角。
- 模型配置单独保存在 `%LOCALAPPDATA%\DigitalTwinIndustrialAutomationPlatform.NativeWpf\yolo.json`。

手动入口用于图片或相机采样帧分析。连续自动识别通过“自动引擎 / 配置”启用，
支持类别到产品的显式映射、ROI、轨迹观察和可选轮廓复核。
默认仍使用原有轮廓配方，检测框面积不会写成产品轮廓面积。
使用方法见 [YOLO 连续识别与产品映射](AUTOMATIC_YOLO.md)。

## 源码与许可

上游提交为 `8abc86a9beedc03dd324c7e60bf184a11655c2f2`，包版本 `8.4.207`。
`Native/third_party/ultralytics/SOURCE.json` 保存来源与原文件校验值。
使用的文件仅限 OpenCV DNN 推理、共享前后处理、绘制、类型和 COCO 名称。

在副本上的适配包括：支持模型字节和自定义名称；检查输出形状及有限值；
分类阈值过滤；修正低分辨率语义分割输出的填充裁剪；OpenCV 5 CPU 目标适配；
按四空格、Allman 和命名空间缩进格式化。原始 `D:\YOLO` 源文件未编辑。

上游代码和模型适用 Ultralytics AGPL-3.0 / 商业许可条款，完整上游许可保存在
`Native/third_party/ultralytics/LICENSE`，构建和发布会复制为
`licenses/Ultralytics-AGPL-3.0.txt`。

## 重新导出默认模型

运行应用不需要以下 Python 环境。开发时可创建独立环境，复用已安装的 CPU PyTorch：

```powershell
python -m venv --system-site-packages artifacts\yolo-export\venv
.\artifacts\yolo-export\venv\Scripts\python.exe -m pip install onnx polars ultralytics-thop torchvision==0.27.*
Invoke-WebRequest -Uri 'https://github.com/ultralytics/assets/releases/download/v8.4.0/yolo26n.pt' -OutFile artifacts\yolo-export\yolo26n.pt
.\artifacts\yolo-export\venv\Scripts\python.exe tools\export_yolo.py --weights artifacts\yolo-export\yolo26n.pt --output models\yolo26n.onnx
```

`--source-root` 默认指向 `D:\YOLO\ultralytics`，可显式更改。
脚本使用 FP32、640×640、opset=12、网格输出，关闭简化和动态尺寸，并同时生成类别表。
PyTorch 与 torchvision 应按本机版本匹配；本次导出使用 CPU PyTorch 2.12.1。

## 验证

```powershell
.\Build.ps1 -Configuration Release -Verify
dotnet run --project tests\Verify.csproj -c Release -p:SkipNativeBuild=true -- --verify-yolo
dotnet run --project tests\Verify.csproj -c Release -p:SkipNativeBuild=true -- --render-yolo-ui
```

YOLO 检查覆盖网格输出、按类 NMS、端到端输出、空结果、阈值、坐标还原、
灰度/BGRA、中文模型路径、中文与转义类别名、六类任务、损坏模型、非法输出形状和掩膜维度。
真实模型对上游 `bus.jpg` 检出公交车及多名行人；标注图、JSON 与离屏界面图保存在
`artifacts/verification`。其余任务使用小型 ONNX 网络验证格式与绘制，未逐一下载真实权重。
小型网络已随测试提供，重建需要 Python ONNX 环境和 `tools/create_yolo_fixtures.py`。

实体相机采样需要现场连接设备验证；自动检查不打开相机或连接实体机器人。
