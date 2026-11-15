# 机器人 TCP 报文协议 v1 / v2

平台默认执行目标现为独立三维沙盘，通过当前用户的本机双向命名管道通信，不需要 TCP 地址或实体机器人。
沙盘模式强制等待仿真执行反馈，且记录为 TwinSimulation。此处 TCP 协议保留供兼容适配器使用。
双向管道协议与无硬件样例见 [沙盘联动说明](docs/TWIN_LINK.md)。

## 第一阶段：到料与执行闭环

自动识别默认使用视觉到料触发。每次启动必须先获得连续的稳定空场采样，
然后为到料分配独立 `ItemId`；连续稳定匹配同一产品后只发送一次。
只有连续稳定空场才能允许下一件，同一件的识别波动不会解锁去重。
空场要求所有适用配方的有效轮廓数均为零，多目标、未匹配和多重匹配均不视为空场。
稳定采样数可在界面设置（1～20，默认 3）。稳定判定至少等待十秒，低频时按所需帧数延长。
稳定的无匹配、多目标或多重匹配会停止并要求处理产品。

视觉触发依赖阈值、光照与采样频率，工件之间必须有足够空场间隔。
真实光电/PLC 到料可以通过 `IArrivalSignal` 适配器接入 `RunAsync`，接口读取失败应抛出异常。
当前界面使用视觉触发，尚未包含厂商 PLC 驱动。该流程是单工位串行流程，不支持流水线并发追踪。

默认保持 v1，仅通知类型，不等待执行反馈。启用界面的“机器人 v2 执行反馈”后，
请求 `version` 为 `2`，并增加非空 GUID `itemId`。产品类 `productId` 与物件 `itemId` 含义不同。
v1 的本地逐件编号保存在运行日志，协议中的可空 `itemId` 不作为 v1 执行标识。

v2 服务端应使用相同的 `runId + sequence + itemId` 回送 NDJSON：

```json
{"type":"robot_feedback","version":2,"runId":"a5dbb3c3-6289-43d2-804a-cde4b075ac8b","sequence":12,"itemId":"e07c4eb8-f061-4a3a-a422-b107936bc26d","status":"accepted"}
```

状态依次为 `accepted` → 可选 `executing` → `completed`。`busy` / `failed` 表示异常。
身份不匹配的旧反馈忽略；无效 JSON、错误状态顺序、断线或超时停止流程。
单行最多 16 KiB，接收队列最多 64 行，超过限制关闭连接。
确认超时默认 5 秒，收到首次 accepted 后启动完成超时，默认 30 秒；重复确认不延长超时。
未发送新产品前须完成上一件，收到 completed 也仍需稳定离场才能重新触发。

失败和取消不自动重发，发送/执行结果可能未知。停止后须现场核对产品和机器人状态，
点击“现场处理完成，复位异常”，重新连接并清空工位后再启动。
复位仅解除应用的异常锁定，不向机器人下发复位或运动指令。
运行日志在采样记录中增加 `ItemId`、`WorkflowState`，并混合记录 `send_intent` 和 `robot_state`
事件，用于追溯发送意图、已接收、执行中和完成；发送意图不代表执行成功。

本机模拟（不控制实体设备）：

```powershell
python tools/robot_tcp_simulator.py --host 127.0.0.1 --port 5000 --split
python tools/robot_tcp_simulator.py --result busy
python tools/robot_tcp_simulator.py --result silent
```

模拟器对 v1 只记录，对 v2 自动回复；`--delay` 控制状态间隔，`--result failed` 模拟执行失败。

## 连接角色与格式

第三阶段新增可选 `recognitionMethod` 和 `yolo` 字段，见 [连续识别说明](docs/AUTOMATIC_YOLO.md)。
纯 Yolo 没有轮廓测量，面积、周长及其误差为 JSON null；接收端须按方法适配空值，
要求数值的既有网关应使用 Contour 或 YoloWithContour。像素框和轨迹号不代表机器人运动指令。

- 平台是 **TCP 客户端**，工业机器人或其网关是 **TCP 服务端**。
- 在模块内设置域名/IP 和端口，先点击“连接机器人”，再点击“开始自动识别”。默认地址 `127.0.0.1:5000` 用于本机调试，实际使用时填写机器人/网关地址。
- 数据编码 UTF-8，无 BOM；每条报文是一个 JSON 对象，末尾追加单个换行字节 `0x0A`（`\n`），即 NDJSON。
- TCP 会拆包/粘包，接收端必须按字节缓存并以换行分帧，不能把一次 Socket Receive 当作一条完整消息。

## 成功识别报文

```json
{"type":"product_recognized","version":1,"runId":"a5dbb3c3-6289-43d2-804a-cde4b075ac8b","sequence":12,"timestamp":"2026-10-18T08:00:00+00:00","productId":"c2829863-0224-46c7-b80e-95cadb47a80e","productType":"螺栓A","areaPx2":6894.0,"perimeterPx":331.5,"areaErrorPercent":1.1,"perimeterErrorPercent":0.7}
```

| 字段 | 含义 |
| --- | --- |
| type / version | 固定为 `product_recognized` / `1` |
| runId | 每次启动自动识别生成的新运行 ID |
| sequence | 本次运行的采样序号；未匹配的采样不发送，因此报文序号可能有间隔 |
| timestamp | 发送时 UTC ISO 8601 时间 |
| productId | 产品类的稳定 GUID |
| productType | 用户自定义产品名称；机器人可按此名称或 productId 选择分拣程序 |
| areaPx2 / perimeterPx | 当前测得的轮廓面积和闭合轮廓周长 |
| areaErrorPercent / perimeterErrorPercent | 当前值与该产品类参考值之间的相对误差百分数 |

JSON 序列化可能将中文编码为 `\uXXXX`，标准 JSON 解析后仍得到原始中文产品名称。

无匹配、多个类同时匹配、无有效目标、多目标、分辨率不一致时 **不发送产品类型报文**，原因写入运行记录。

## 接收端伪代码

```text
监听配置的 TCP 端口
接受平台连接
持续读取字节 → 缓存 → 按换行取出完整 JSON
检查 type、version、runId、sequence、productId/productType
将产品类型映射到机器人自身的分拣程序或工位
由机器人侧既有控制程序执行动作
```

报文只通知产品类型，不包含运动轨迹、目标坐标、速度或直接运动指令；实际分拣动作由机器人侧的接收程序完成。

## 发送与停止语义

- 稳定到料且唯一匹配后发送一条，稳定空场后重新允许下一件；具体规则见上文。
- v1 的“已写入 TCP”仅表示本机写入成功。v2 使用上文定义的接收与完成反馈。
- 写入失败/超时会关闭连接并停止自动识别，不自动重发，不自动重连，避免重复触发。重新连接后由用户再次点击开始。
- 点击停止、切换模块或关闭平台，会取消并等待当前采样流程结束；停止完成后不再产生新报文。已经写入网络的报文不能撤回。取消中断写入时关闭该连接，避免复用残余半包。
- 若机器人需要 ACK、心跳、二进制字段、专用 RAPID/KAREL/PLC 协议等，需根据其真实协议修改 `Recognition/TcpRobotClient.cs`，不能直接假定机器人支持本 JSON 格式。
