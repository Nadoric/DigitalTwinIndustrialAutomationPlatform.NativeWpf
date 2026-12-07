# WPF + C++ DLL 数字孪生工业自动化平台

界面使用 C# WPF / .NET 10；图像算法、相机取帧和特征比较使用 C++ DLL，使用 `opencv 5.0.0`。

## 界面预览

![数字孪生工业自动化平台：识别与分拣系统界面](docs/images/app-overview.png)

## 打开和运行

用 Visual Studio 打开根目录的 `DigitalTwinIndustrialAutomationPlatform.NativeWpf.sln`，选择 `Debug | x64` 或 `Release | x64`。将 `DigitalTwinIndustrialAutomationPlatform.Wpf` 设为启动项目，按 F5。

本机已使用 Visual Studio 18、MSVC v143、Windows SDK 和 .NET SDK 10.0.403 构建。重新安装开发环境时，需要 .NET 桌面开发、使用 C++ 的桌面开发，以及 MSVC v143 x64 工具集。

也可以在项目根目录运行：

```powershell
.\Build.ps1 -Configuration Debug
.\Build.ps1 -Configuration Release -Verify
```

脚本会先生成 C++ DLL，再生成 WPF，并将原生运行库复制到程序目录。`-Verify` 会执行算法和机器人 TCP 回环集成验证，不连接实体机器人。

脚本构建的程序入口：

```text
Wpf\bin\Release\net10.0-windows\win-x64\DigitalTwinIndustrialAutomationPlatform.NativeWpf.exe
```

使用 Visual Studio 的 x64 解决方案构建时，输出目录可能多一层 `x64`：`Wpf\bin\x64\Release\net10.0-windows\win-x64`。

## 项目结构

```text
DigitalTwinIndustrialAutomationPlatform.NativeWpf.sln
├─ Wpf/                 原有 WPF 界面、文件管理、产品库、机器人通信
│  ├─ Interop/          P/Invoke、SafeHandle、图像显示转换
│  ├─ Services/         图像工具的界面适配层
│  └─ Recognition/      产品配方组织、采样流程、持久化和通信
├─ Native/
│  ├─ include/dt_vision.h  对外 C ABI 接口
│  ├─ src/dt_vision.cpp    C++ 算法和 OpenCV 相机实现
│  ├─ OpenCV.props        两种配置使用的 OpenCV 路径与链接库
│  └─ DigitalTwin.Vision.Native.vcxproj
├─ tests/               调用实际 C++ DLL 的 .NET 集成验证
├─ BuildNative.ps1      单独构建原生 DLL
├─ Build.ps1            构建完整应用，可选运行验证
├─ NativeRuntime.targets  自动构建和复制 DLL 的项目规则
├─ Publish.ps1          自包含 Release 文件夹发布
└─ source-manifest.json  原项目源文件 SHA-256 基线
```

调用关系：`WPF 操作 → C# 适配层 → P/Invoke → DigitalTwin.Vision.Native.dll → OpenCV 5.0.0`。

## 源码排版与注释

C# 和 C++ 均使用四空格缩进，命名空间内部再缩进一层。函数、条件和循环展开书写，长参数列表按行排列，独立语句分别占行。根目录的 `.editorconfig` 提供编辑器设置，`.clang-format` 保存自动排版规则。

项目源码注释统一使用简体中文。C# 成员函数使用 XML 文档说明用途、处理要点、参数和返回值；局部函数使用对应的普通注释，主构造函数的说明写在类型声明上。C++ 的内部函数和公开接口使用文档注释。涉及动态库、相机、文件和网络的函数还说明资源所有权、线程约束、取消或失败处理。

## 已支持的算法

已接入 `D:\YOLO` 的 Ultralytics C++ YOLO 推理算法，并附带可直接运行的 YOLO26n ONNX 模型。
打开图片或采样相机帧后，点击“YOLO 识别”（`Ctrl+Y`）；可配置模型、查看结果、保存标注图和导出 JSON。
支持检测、分割、姿态、旋转框与分类等任务；默认模型识别 COCO 80 类。
完整使用方法、模型替换、验证范围和上游许可见 [YOLO 接入说明](docs/YOLO.md)。

- 灰度化；高斯、中值、双边、均值滤波。
- Sobel、Scharr、Prewitt、Roberts、Laplacian、LoG 微分与 Canny 边缘检测。
- 固定阈值、灰度区间、Otsu 分割及前景反转。
- 开、闭、腐蚀、膨胀及边缘间隙闭合。
- 轮廓提取、最小面积筛选、目标计数、面积和闭合周长测量及标注。
- 归一化相关系数模板匹配、位置和分数计算。
- 灰度直方图和均值、标准差统计。
- 面积/周长相对误差与容差判定，唯一匹配、多重匹配和无目标状态判定。
- OpenCV 图像编解码与 DirectShow 相机打开、读取和释放。

WPF 保留菜单、页面布局、预览、产品建档、配方存储、自动采样调度、日志、TCP 报文和退出协调。C# 算法服务仅负责传递参数和生成界面说明，算法计算在 C++ 中完成。建档和自动识别共用同一 C++ 测量入口。

保留原有的“先灰度、再滤波、再分割/边缘、最后测量”顺序，以及产品 JSON 和机器人 NDJSON 报文格式。历史产品目录可通过“加载产品库”手动导入；原有旧版彩色滤波流程的产品仍要求重新建档。升级 OpenCV 后，对容差要求严格的产品建议用相同光照和分辨率重新测量参考值。

## Debug 和 Release

| 配置 | C++ 链接库 | 运行库 |
|---|---|---|
| Debug x64 | `opencv_world500d.lib` | `opencv_world500d.dll` |
| Release x64 | `opencv_world500.lib` | `opencv_world500.dll` |

两者都生成 `DigitalTwin.Vision.Native.dll`，分别位于 `artifacts\native\Debug` 和 `artifacts\native\Release`。程序输出还会复制 `opencv_videoio_ffmpeg500_64.dll`。运行所需的 OpenCV DLL 与程序放在同一目录，不依赖系统 PATH 来选择 OpenCV 版本。

如需调整 OpenCV 位置，修改 `Native\OpenCV.props` 和 `NativeRuntime.targets` 的默认路径，或对命令行构建传参：

```powershell
.\Build.ps1 -Configuration Release -OpenCvRoot 'D:\opencv\5.0.0\opencv'
```

## DLL 接口约定

OpenCV 的包含目录在 `Native\OpenCV.props` 中标记为外部 SDK，不分析其模板实现。项目自身的警告级别仍为 `/W4`，可在 Visual Studio 中运行 C++ 代码分析。DLL 入口使用显式的指针条件检查；测试还覆盖空指针输出、空设置和输出地址重叠等无效 C ABI 调用。

`dt_vision.h` 是完整的公开接口。接口使用 `extern "C"` / `__cdecl`，只有定长整数、double、字节缓冲区和不透明句柄跨越边界。结构体按 8 字节对齐，ABI 版本为 1；设置结构为 104 字节，统计结构为 72 字节。

所有处理函数返回状态码，C++ 异常在 DLL 内捕获。错误说明通过线程局部 UTF-8 字符串返回，由 C# 转成异常。图像、相机和编码缓冲区都由原生 DLL 分配及释放；C# 使用 SafeHandle 维护图像与相机生命周期。输入图像不在原地修改，图像显示时才把像素复制为可跨线程使用的冻结 BitmapSource。相机由工作线程顺序读取和释放。

新增算法时，先在 C++ 中实现并增加接口/操作编号，再在 `Interop` 中声明对应入口，最后接入 WPF 命令。如果修改结构体布局，应同步更新 C++/C# 定义和 ABI 检查。

## 分拣工作站第一阶段

自动识别已加入视觉到料、启动空场确认、逐件编号和离场去重。
同一工件稳定停留只发送一次；稳定空场后才能处理下一件。
界面可选启用机器人 v2 执行反馈，显示接收、执行、完成及异常状态。
异常或人工停止后需要现场处理并复位；没有自动重发。
新参数包括稳定采样数、确认超时与完成超时，随自动识别配置保存。
默认 v1 通知模式仍不代表机器人执行完成。实际设备须实现相应协议后才能使用 v2。
完整状态、接入边界、日志格式与模拟步骤见 [机器人协议](ROBOT_PROTOCOL.md)。

## 运行追溯与统计（第二阶段）

识别模块的“运行记录”页新增“历史查询 / 图片追溯 / 统计”入口。
支持按到料日期、产品、机器人端点和结果筛选，按件编号统计到料、稳定识别、发送、完成及异常。
新运行保存逐件原图/标注图和参数版本快照，可配置图片保留天数与容量上限；支持 CSV 查询结果与 ZIP 证据导出。
旧日志可兼容查询，无件编号的记录仅统计采样次数。使用方式与统计口径见 [运行追溯说明](docs/HISTORY.md)。

## YOLO 连续识别与产品映射（第三阶段）

机器人参数区新增“自动引擎 / 配置”，支持轮廓、YOLO 类别识别和 YOLO＋轮廓复核。
自动运行复用模型会话，支持推理频率、阈值、ROI、类别到产品 GUID 的映射及跨帧轨迹观察。
区域内唯一目标稳定后才发送，多目标或复核失败停止待处理，延续逐件去重、执行反馈和图片追溯。
纯 YOLO 不提供轮廓测量，接收端需支持空测量字段。详见 [连续识别说明](docs/AUTOMATIC_YOLO.md)。

## 独立三维沙盘联动

第四阶段已按无 PLC、无实体机器人场景增加本机双向执行：选择“连接独立三维沙盘”，
点击“开始自动识别”默认循环当前产品库样本并自动生成空场，无需相机或回放目录。
通过独立管道接收真正仿真入仓反馈，支持图片序列输入、状态心跳、异常取消及映射持久化。
运行与历史记录明确标记为沙盘仿真，旧只读遥测不会重复创建工件。
可直接使用 `samples/twin-link-demo`，详见 [双程序联动操作步骤](docs/TWIN_LINK.md)。

配套沙盘位于 `D:\WorkSpace\Codex\RobotVisionSortingTwin`，为独立 C# / WPF 工程与独立程序。两项目没有程序集或项目引用关系。

“产品与机器人 → 同步到独立三维沙盘”为可关闭的只读遥测入口，默认启用。平台通过当前 Windows 用户的本地命名管道 `RobotVisionSortingTwin.v1` 发布产品目录、自动识别启停、采样结果及缩略图；不改变原有相机采集、识别配方和机器人 TCP 报文。沙盘未启动或断开不会阻塞原识别回调。

在沙盘顶部打开“联动设置”，将真实产品映射到 A / B / C 仓，再勾选“跟随平台”。本平台开启自动识别后，沙盘收到结果并生成分拣动画；停止识别后沙盘暂停。动画完成是仿真结果，不代表真实机器人已执行。完整说明见独立沙盘的 `README.md` 和 `docs\INTEROP.md`。

发布器验证可运行：`dotnet run --project tests/Verify.csproj -c Release -p:SkipNativeBuild=true -- --verify-telemetry`。

## 数据隔离

新应用的参数、产品库索引和运行日志使用：

```text
%LOCALAPPDATA%\DigitalTwinIndustrialAutomationPlatform.NativeWpf\
```

不会自动导入或覆盖旧应用的配置和索引。产品图像仍保存到界面中选择的产品目录。

## 发布和验证

```powershell
.\Publish.ps1
```

生成 `artifacts\publish\Release_<时间>_<编号>` 文件夹，包含 .NET 运行时、WPF 程序、算法 DLL、OpenCV DLL 和 OpenCV/FFmpeg 许可文件。应完整复制整个文件夹；其他机器需安装 Visual C++ x64 Redistributable 和相机驱动。

集成验证覆盖原生 ABI、失败路径、中文路径编解码、全部滤波/边缘算子、灰度优先流程、测量、产品保存恢复、五类识别状态、模板匹配、并发图像处理、TCP 报文、自动采样和退出持久化。WPF 离屏显示验证图保存在 `artifacts\verification`。实体相机和实体机器人需要在连接硬件后现场联调；当前自动验证使用合成图像和本机 TCP 服务。

Debug 运行时可能输出可选 TBB/OpenMP 插件未找到的 INFO 信息。本机 OpenCV 安装未携带这些可选插件，OpenCV 会使用内置后端，图像算法验证已通过。

## 开源许可证

本项目的原创程序代码采用 [GNU 通用公共许可证第 3 版](LICENSE)，仅适用第 3 版，SPDX 标识为 `GPL-3.0-only`。

随附的 Ultralytics 推理代码和模型继续适用上游条款，见 [YOLO 接入说明](docs/YOLO.md)。其他第三方组件继续适用各自的许可证。
