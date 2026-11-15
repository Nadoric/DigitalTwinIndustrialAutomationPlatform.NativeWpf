# 独立三维沙盘双向联动（第四阶段）

本阶段按当前使用方式实现：不接 PLC 或实体机器人，平台通过本机命名管道驱动独立沙盘，
沙盘从实际仿真状态返回接收、执行、完成及异常反馈。两项目没有程序集引用关系。

## 无硬件样例

仓库中已提供 `samples/twin-link-demo/product` 产品档案和 `samples/twin-link-demo/frames` 图片序列。
序列包含空场、第一件持续驻留、空场、第二件持续驻留、最后空场，共 21 帧。

1. 启动独立沙盘 `D:\WorkSpace\Codex\RobotVisionSortingTwin\bin\Release\net10.0-windows\RobotVisionSortingTwin.exe`。
2. 在沙盘勾选“跟随平台”。需要从旧演示切换或清理遗留仿真物件时，先点击“复位”。
3. 启动平台，在“加载产品库”中选择 `samples/twin-link-demo/product`。
   测试时当前库只保留样例产品；移出旧产品仅改变库索引，不删除原档案。
4. 勾选“连接独立三维沙盘（仅仿真）”。默认直接循环当前产品库原图，无需选择相机或回放目录。
5. 自动引擎选择 Contour，稳定采样数设为 3，采样频率可设为 2 Hz，确认超时 5 秒，完成超时 30 秒。
6. 点击“连接执行端”。平台同步产品目录后，在沙盘“联动设置”中将“沙盘联动样例方块”分配到一个料仓。
   同一产品只能分配到一个仓，映射按 GUID 自动保存。再次连接/启动时会刷新产品目录。
7. 平台点击“开始自动识别”。程序自动生成空场并依次读取产品库原图，稳定匹配后创建一件沙盘工件；
   等待入仓反馈，再处理下一件。所有产品处理完后继续循环，点击“停止识别”结束。

需要有限图片回放时，勾选“自定义图片回放（可选）”并选择 `samples/twin-link-demo/frames`。
该序列预期完成两件，结束后平台正常停止并通知沙盘暂停。自定义回放同样不需要相机。

正常停止后连接保留，可重新播放。人工停止、超时或异常时，未决结果可能未知：
先在沙盘复位，再在平台点击“现场处理完成，复位异常”，重新连接并播放。不会自动重发。

沙盘模式不再打开或选择相机，默认空场由仿真输入显式生成，产品帧仍通过所选视觉算法实际识别。
既有非沙盘 TCP 兼容模式保留相机或图片序列输入，默认使用沙盘。

## 显示与追溯

- 平台显示沙盘跟随模式、暂停、急停、在途数、仿真完成数、仓位数量及机械臂进度。
- 提交识别命令时同时发送最长边 320 像素的可选标注预览，沙盘视觉窗口可在动作执行期间显示。
- 沙盘顶部与联动面板显示执行状态，料仓未映射、满仓、急停、暂停、复位、关闭均不会返回虚假完成。
- 每条采样与逐件快照带 `ExecutionDomain=TwinSimulation`；详情显示“沙盘仿真完成”。
- 历史统计区分沙盘完成与既有 TCP 完成；CSV 包含执行域，JSON/ZIP 保存完整上下文。
- 主界面“匹配帧”是采样数，“已提交件”是发送件数，实际完成件数在历史统计与沙盘中查看。

沙盘完成只证明软件状态机已完成仿真入仓，不代表任何实体设备动作。
图片回放不循环、不丢中间帧，按文件名不区分大小写排序；建议用固定宽度数字命名。
回放图片必须与产品档案分辨率一致。损坏图片或分辨率不符会停止，未完成件保留为未知。

## 双向协议

管道：`RobotVisionSortingTwin.Execution.v1`，沙盘服务端、平台客户端，InOut / Byte / CurrentUserOnly。
UTF-8 NDJSON，命令单行不超过 65536 字符，发送反馈队列容量 64，满时断开而不静默丢反馈。
只读遥测仍使用 `RobotVisionSortingTwin.v1`，两条通道独立。

- `twin_hello`：`protocol=robot-vision-twin/execute-v1`，version=1，随机 runId/itemId，sequence=0。
- `twin_session`：同一握手结构，加 products（最多 128 项，仅 Id / Name）；同步目录而不自动选择料仓或切换模式。
- `product_recognized`：沿用机器人 v2 JSON，必须有 runId、sequence、itemId、productId、productType。
  可带 imageJpeg（最多 48000 字符），其他视觉字段保留供观察。
- `robot_feedback`：version=2，原样返回三重身份，status 为 accepted / executing / completed / busy / failed，
  包含 simulationOnly=true 和可选 message。
- `twin_heartbeat`：平台约每秒发送；沙盘超过 5 秒未收到完整消息会断开并暂停未决执行。
- `twin_state`：沙盘约每秒发送，包含 protocol、simulationOnly、模式、暂停、急停、报警、在途、料仓、完成计数和进度。
  平台超过 4 秒没有有效状态会断开，状态不会挤入产品反馈队列。
- `twin_stop`：正常回放结束时发送并等待确认，沙盘暂停。取消或断线则不等待停止握手，保留未决件待处理。

执行采用单工位串行方式：已有在途物件时返回 busy；未启用跟随或未映射料仓时返回 failed。
accepted 在仿真物件入队时产生，executing 在机械臂真正取到该物件时产生，completed 在该物件计入料仓后产生。
同一运行/件编号重复命令不重复创建工件；缓存最多保留 256 件反馈，同运行已处理序号另行保留，缓存淘汰后也拒绝旧序号。
进程内最多记录 1024 个运行序号会话，达到上限拒绝新会话；重启后不保留执行缓存，因此客户端不自动重放或重发。

双向通道连接期间，旧采样遥测仅观察，不再据此创建仿真物件，避免双重上料。
只读模式下新版采样按件编号去重，旧版缺少编号的消息维持原观察行为。
料仓映射保存于 `%LOCALAPPDATA%\RobotVisionSortingTwin\product-routes.json`，不写入平台数据目录。

## 验证与样例生成

```powershell
dotnet run --project tests/Verify.csproj -c Release -p:SkipNativeBuild=true
dotnet run --project tests/Verify.csproj -c Release -p:SkipNativeBuild=true -- --create-twin-demo
dotnet run --project tests/Verify.csproj -c Release -p:SkipNativeBuild=true -- --verify-twin-execution D:\WorkSpace\Codex\RobotVisionSortingTwin\tests\bin\Release\net10.0-windows\RobotVisionSortingTwin.Verify.exe
dotnet run --project tests/Verify.csproj -c Release -p:SkipNativeBuild=true -- --verify-twin-sample-input D:\WorkSpace\Codex\RobotVisionSortingTwin\tests\bin\Release\net10.0-windows\RobotVisionSortingTwin.Verify.exe
```

跨进程测试启动隔离的沙盘测试宿主，使用随机管道名，不占用正在使用的沙盘管道。
宿主复用真正的仿真状态机并加速固定步推进；生产沙盘按界面时钟推进。
覆盖两件识别、驻留去重、接收/执行/完成、标注预览、正常结束暂停、空闲心跳、重复命令和执行中取消。
