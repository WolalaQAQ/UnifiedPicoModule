# 更新日志

[English](CHANGELOG.md) | 简体中文

## [0.6.0] - 2026-12-14

### 新增
- **新增 `PicoFacialBridge` 纯 TCP 传输模式（`Bridge.Transport: "Tcp"`）**：新增带长度前缀的 TCP 客户端（`BridgeTcpSource`），默认连接 `127.0.0.1:19030`（可通过 `Bridge.IP` 与可选 `Bridge.Port` 覆盖），配合 **`PicoFacialBridge v0.9.0+`** 与 `adb -d forward tcp:19030 tcp:19030` 使用。在校园网 AP 隔离等局域网不可互通场景下，仅靠普通 USB 数据线即可传输眼面捕，无需中继 `.exe` 或 USB 网络共享。
- **TCP 路径完整对齐 `BridgeSplit` 能力**：支持跨拆包与粘包的 `[2 字节小端无符号长度][原始报文]`（1–4096 字节）增量解析、`PXR_MODE` 能力协商、`E` / `A` / `F` / `X` v1/v2 解码、`MARCO\0` / `POLO` 心跳、`SetExternalMouthActive` 外部/整嘴面捕动态让路（保持眼动不中断）、头显 Bridge 未启动时 `adb forward` 秒断按 `ReconnectMs` 节流重试，以及退出时发送 `STOP` 并优雅半关闭写端。
- **新增 TCP 传输自动化测试套件**：新增 `tools/BridgeTcpTests` 与 `tools/test-bridge-tcp.ps1`（覆盖配置校验、拆包粘包、外部面捕重协商、瞬断重试、非法长度断开恢复与异常断连重连），并已接入发布工作流。

### 设计理由
- 将传输无关的快照发布、去重时钟、诊断统计与生命周期管理提取至 `TrackingSourceBase`，使 `BridgeUdpSource`、`StreamingUdpSource` 与 `BridgeTcpSource` 共享完全一致的解码与超时语义，同时让 `UnifiedPicoModule` 严格保持纯网络接收器定位，不引入任何 ADB 或 USB 设备管理代码。
- 默认保持 `Bridge.Transport: "Udp"`、`Bridge.Port: null`，完全向下兼容现有 `v0.5.0` 配置文件与局域网自动发现流程。

### 注意事项
- 同一份 DLL 继续兼容 **VRCFaceTracking 5.4.5** 与 **VRCFT 6.0.0.0**。
- TCP 模式仅支持 `BridgeSplit`（不支持 `DaemonLegacy536`），需配合 **`PicoFacialBridge v0.9.0+`**。物理拔插 USB 线后若端口转发规则消失，重新执行一次 `adb -d forward tcp:19030 tcp:19030` 即可，模块会自动重连且无需重启 VRCFT。
- 已通过 `BridgeTcpTests`（7/7）、`TongueTests`（47/47）、VRCFT 5.4.5（19/19）与 VRCFT 6.0.0.0（30/30）兼容检查、与 `PicoFacialBridge` Java `LoopbackTcp` 实时跨语言互通测试，以及由 [@Enderingit](https://github.com/Enderingit) 在 PICO 4 Pro（PICO OS 5.13.7.S、`PicoET-Enhance 2.9.0`、`PICO 互联 10.6.6` 有线串流、Steam VRCFT、VRChat）上完成的短时端到端实测（`X` v2 约 90 Hz、`drops=0`，含拔插恢复）。数小时级长时稳定性尚未实测。

## [0.5.0] - 2026-12-06

### 新增
- **接收 PC 端嘴部扩展与舌部追踪数据（`MFR1`，实验功能）**：将 `v0.5.0-beta.1` 的整嘴接收能力正式合入主线，与 **`PicoET-Enhance v2.9.0+`** 配套使用。通过 IPv4 环回 UDP（默认 `127.0.0.1:45682`，可在 `UnifiedPicoModule.json` 中通过 `Tongue.Enabled` 与 `Tongue.Port` 配置）接收 `PicoET PC Studio` 发出的 50 通道整嘴与舌部结果（伸舌、舌左/右、舌上/下、卷舌及细分唇颊表情），同时兼容 `TJR1` / `TJR2` 仅舌头数据包。
- **与头显原厂面捕无感切换**：当 PC Studio 发送的 `MFR1` 覆盖全部 33 个原厂嘴部通道时，模块自动暂停 `PicoFacialBridge` 的原生面部订阅（`PXR_SUB` 掩码 `3 → 1`），同时保持 **90 Hz 眼动追踪不断流**；停止 PC Studio 输出或超时后，自动恢复头显原厂面部追踪。
- **部分通道安全保护**：当 `MFR1` 仅包含部分通道（例如仅 6 路舌头个人模型，或头显原生标签暂时断流）时，仅覆写有效通道，自动保留头显原厂下颌与嘴唇驱动。
- **兼容 VRCFT 5.4.5 与 VRCFT 6**：同一份 DLL 完整保留 `v0.4.1` 的 VRCFT 6 瞳孔兼容行为。

### 设计理由
- **混搭与逐通道路由交给 PC Studio 实时控制**：无需修改模块 JSON 或重启 VRCFaceTracking，即可在 PC Studio 界面中实时切换「精选混合 / 全量混合 / 仅用模型」与单个通道来源；不使用 PC Studio 整嘴功能的用户原有 `Bridge → UnifiedPicoModule` 直连路径零改动。

### 注意事项
- **实验功能说明与反馈／数据集征集**：配套 `PicoET-Enhance v2.9.0+` PC Studio 的嘴部扩展与舌部追踪目前仍为实验功能，暂无法确定不同用户的跨人泛化表现。非常欢迎大家体验后通过 [GitHub Issues](https://github.com/WolalaQAQ/PicoET-Enhance/issues) 或交流群多向我反馈；如果愿意用 PC Studio 录制素材并提供数据集帮助改进跨人泛化，更是万分感谢！
- **配对与默认值**：`Tongue.Enabled` 默认为 `true`、端口 `45682`。若日常使用「PICO 眼追 + Cymple 面捕」（`DisableFaceTracking: true`），模块不会打开 `45682` 端口，也不会写入任何外部嘴部通道。
- **旧配置向下兼容**：旧版配置中的 `Tongue.MouthMode` 与 `Tongue.HybridChannels` 已不再需要，保留在 JSON 中时会自动忽略而不报错。

## [0.4.1] - 2026-11-05

### 新增
- 同一 DLL 支持 Steam VRCFT 6.0.0.0（`3d363792`）与 VRCFT 5.4.5。
- 修复 VRCFT 6 将缺失瞳孔测量编码成缩瞳的问题；实测值和 VRCFT 5 配置的中性直径保持原有行为。
- 增加两版官方宿主的隔离兼容检查，覆盖原生 OSC 输出与旧 Avatar 路由。

### 设计理由
- 只在 SDK 写入边界使用 VRCFT 6 的无测量标记，来源选择、后处理和配置默认值不变。
- 继续基于 5.4.5 编译，复用宿主已有 OSC 发送器，不附带替换宿主或 SDK。

### 注意事项
- 官方 5.4.5 与 Steam 6 组件检查覆盖模块加载、通道所有权、输入时钟、瞳孔有效性／过期和实际 OSC 序列化。真实 Cymple／VRCFT 6 混搭与 Avatar 渲染尚未测试。

## [0.4.0] - 2026-10-17

### 新增
- 接收 BridgeSplit `X` v2，分别维护左右眼与嘴的源时间、更新位、接收序号和新鲜度。
- 诊断分别记录各组接收、处理和快照合并，以及 SDK 新写入、重复写入和耗时分布。
- VRCFT 在后台运行时，让模块进程的定时精度保持有效。测试中，模块的消费速率因此恢复到约 90 Hz。

### 设计理由
- 仅对有新源样本的组运行处理。眼快帧保持嘴部输出，不重复推进嘴部平滑、舌头保持或通道增益。
- 保存模块进程原有的 Windows timer 策略，追踪期间仅关闭 `IGNORE_TIMER_RESOLUTION`；停止或失败时只还原该位原有的控制／状态设置，保留其他位的当前值。官方 VRCFT 5.4.5 的定时精度请求可在后台生效，不调整优先级或 CPU 节流。这只作用于模块自己的沙盒进程，不触及 VRCFT 宿主进程。
- 改为基于官方 VRCFaceTracking 正式版提交 `7add148`（Steam 版，程序集 5.4.5.0）构建，不再使用更新的上游提交。模块代码及其输出在两者下完全一致。

### 注意事项
- 保留 `X` v1 及其他现有格式；`X` v2 需要 PicoFacialBridge 0.5.0 及以上与 PicoET-Enhance 2.3.0 及以上。配置默认值、表情来源的视线／眼睑和实测瞳孔处理不变。
- 已在 PICO 4 Pro 上、官方 VRCFT 5.4.5 下完成一次 84 秒的真人佩戴 Virtual Desktop 验证（Cymple 嘴部加 PICO 眼部），并验证了仅 PICO 的眼部与眼面同开。每秒约有 89.7 个 `X` 包到达，每个包都带新的眼部源。这是短时验证，不是长时间稳定性测试。
- SDK 写入数不等于 OSC 或 Avatar 刷新率。官方宿主把模块输出交给 OSC 时约为 61–78 Hz；PicoET-Enhance README 中介绍的补丁可将其提高到约 87–88 Hz。

## [0.3.0] - 2026-10-15

### 新增
- 解码 BridgeSplit `X` v1 包，在标准眼部/面部形态之外接收独立右内眉和逐眼质量状态。
- 所有发送端和数据包类型统一由表情模型驱动：视线来自 `EyeLook` 形态，眼睑开合来自 `1 - EyeBlink`；独立表情 `X` 包同样如此。

### 变更
- 83 字节 `E` 包保留原线格式，现在只提供实测瞳孔直径；包内的原生视线与睁眼度字段仍会解码，但不参与输出。
- 已移除的字段不会导致旧配置加载失败：它们按未知键记录并忽略，配置文件不会被改写。

### 移除
- 移除原生 gaze/openness 解析分支与 `AdaptiveGazeFilter` 平滑滤波器。
- 移除 `EyePolicy`、`OpennessPolicy`、`GazeSmoothing`、`LegacyPerEyeGaze` 配置项。

### 设计理由
- 记录逐眼缓存的来源，使首个无效的 `X` 眼不会继承此前的融合／原生或普通表情数值；其后的无效样本保持本眼最近有效值。
- 普通包与独立包统一走表情来源，行为一致，并去掉一个仅经离线选参的平滑环节。
- 保持官方 VRCFT 兼容及左右独立眉值。合并眉的平均规则由宿主／角色参数决定，不包含宿主替换或针对角色的最大值复制模式。

### 注意事项
- 需要发送端支持 `X`：PicoFacialBridge 0.4.0 及以上；逐眼独立表情还需要 PicoET-Enhance 2.2.0 及以上。普通模式仍接受 Bridge 0.3.0 及以上；旧接收端会拒绝 `X`。质量状态 -1 仍为未知，但所提供的数据可使用。
- 已在官方 VRCFT 5.4.5 上与 PicoFacialBridge 0.4.0、PicoET-Enhance 2.2.0 验证：录制眼图经原生眼部推理回放到达 PC，`E` 与双通道 `X` 的数值与源输出一致。回放使用约 23.7 Hz 录制图像的加速循环，验证的是推理吞吐与传输，不是原始 90 Hz 相机序列。
- Module 与 ConfigTool 的 Release 构建成功。单眼质量失效（状态 0）、参考恢复及长时间实机相机使用仍未验证。Avatar 的合并眉参数会对左右取平均，需要左右分开的眉参数才能呈现独立值。

## [0.2.0] - 2026-10-11

### 新增
- 默认启用原生视线的逐眼 OneEuro 平滑，根据眼睑闭合程度调整强度。
- 新增 `DualLightCutoffHz`、`DualBeta`，可独立调整增强模式的轻档和速度响应；日志显示生效参数及逐眼滤波权重。

### 变更
- 普通视线默认使用 100/4 Hz、Beta=1、Blink 0.30/0.60；dual 默认使用 250/4 Hz、Beta=8、Openness 0.80/0.45。确认窗口为 350 ms，眼睑平滑为 150 ms。
- 新配置及省略字段采用默认值，显式保存的值保留。旧模块配置导入继续关闭新增平滑。

### 修复
- 修复增强模式原生睁眼度失效时临时回退 Blink 的跳变，改为保持本眼最近有效值。
- 视线来源按协议和能力选择，失效时保持；同步自动数据源选择的可用性判定。
- 数据和连接超时默认保持最近输出。新增 `Stale.NeutralizeOnTimeout`，可设为 `true` 恢复超时中性化。
- 平滑配置校验失败时关闭滤波。

## [0.1.2] - 2026-10-10

### 修复
- 普通模式改用 EyeBlink 控制闭眼，修复原生 Openness 固定为 1 时覆盖半闭眼输出的问题。

### 新增
- 新增 `OpennessPolicy`，默认 `Auto`：普通模式使用 Blink，增强模式优先原生 Openness，无效时回退 Blink。可选择 `BlendshapeOnly` 或 `NativePreferred` 固定闭眼来源策略，视线仍由 `EyePolicy` 配置。
- 日志增加睁眼度来源；自动选源和配置迁移支持独立的闭眼策略。

### 验证
- 模块与 ConfigTool 的 Release 构建通过，无警告、无错误；默认配置与示例配置通过校验。
- 待头显真机复测。

## [0.1.1] - 2026-10-03

### 修复
- 先读取不可变的数据源快照，再采样本轮处理时间，避免并发收到的新帧被误判为来自未来，进而短暂清空表情、重置带时间状态的后处理，或误触发数据源回退。
- 来源选择、追踪处理与诊断共用同一组快照和时间戳。

### 验证
- 模块与 ConfigTool 的 Release 构建通过，无警告、无错误。
- 本次并发修复尚未完成头显真机复测或网络调度压力验证。

## [0.1.0] - 2026-10-01

### 新增
- 首个独立的 VRCFaceTracking 接收模块，面向 VRCFT 5.4.5 / .NET 10。
- 支持 BridgeSplit 订阅、旧 daemon 数据包，以及 29765 和 29763 端口的串流格式，提供自动选源与可选回退。
- 提供原生优先的眼动解析、表情映射、可配置后处理，以及离线配置和迁移工具。
