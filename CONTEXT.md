# CONTEXT.md

领域语言与项目心智模型。让所有 Agent 用统一术语沟通。

## 项目一句话

BetterScene：Windows 原生屏幕场景管理工具。把「系统明暗」和「显示器亮度」合成一个场景，一键或定时切换。

## 范围（V1）

### 做

- 每台显示器的**亮度**控制（硬件 DDC/CI、内屏 WMI、硬件不支持时 gamma 兜底）
- **系统深浅色**切换（`AppsUseLightTheme` / `SystemUsesLightTheme`）
- **壁纸**切换（明/暗各一组、可多选、可按时间轮换；还能给单台显示器单独配一套，走 `IDesktopWallpaper`）
- 托盘 + 迷你面板 + 主窗口设置界面，全部 WinUI 3 原生控件
- 快捷键、开机自启、单次场景切换

### 不做（明确排除，不要写入代码）

- 色温 / 夜灯接管（CloudStore / Bond 编解码）
- 强调色、光标、触摸键盘、灰度滤镜
- 对比度、音量、输入源、显示器电源（DDC 次要 VCP）
- 自动调度(日出日落 / 定时 / 电池深色)在 V1.5 已实现;传感器调度留待 V2
- 按应用的 profile —— V2

## 架构心智模型

```
┌────────────────────────────────────────────────────┐
│ BetterScene.App       UI 进程（WinUI 3）            │
│   主窗口（NavigationView）+ 迷你面板 + 托盘           │
├────────────────────────────────────────────────────┤
│ BetterScene.Host      常驻核心（隐藏进程）            │
│   调度器 · 明暗切换 · 主题引擎 COM · 管道服务端        │
├────────────────────────────────────────────────────┤
│ BetterScene.Displays  显示器工作者（隔离进程）        │
│   DDC/CI · WMI 内屏 · gamma 兜底 · 哨兵文件           │
└────────────────────────────────────────────────────┘
```

三进程的原因：

- **Displays 独立**：DDC 的 capabilities 读取与探测有把进程乃至整机挂死的实际案例（Twinkle Tray 的事故记录）。隔离进程 + 哨兵文件是硬性要求。
- **Host 独立**：托盘在主窗口关闭后必须存活；主题切换的 COM 调用耗时数百毫秒到数秒，不能阻塞 UI。

## 术语表

| 术语 | 含义 |
|---|---|
| 场景（Scene） | 一组可一次性下发的目标状态：亮度（每显示器）+ 系统明暗 + 壁纸 |
| 浅色组 / 深色组 | V1 的两个内置场景，对应浅色主题与深色主题 |
| 显示目标（DisplayTarget） | 一台可控制的显示器，持有稳定 ID、后端类型、能力描述 |
| 稳定 ID | `DISPLAY_DEVICE.DeviceID` 去掉接口 GUID 段，形如 `\\?\DISPLAY#DEL41D9#5&abcd&0&UID4352`，硬件+端口级稳定 |
| 后端（Backend） | 亮度控制通路：`Ddc` / `Wmi` / `Gamma` |
| Fast 扫描 | 只试 3 个常见 VCP 码（`0x02`/`0xDF`/`0x10`）判定可用性，秒出结果 |
| Accurate 扫描 | 读 capabilities 字符串解析完整能力集，**有挂死风险**，后台做 |
| 哨兵文件（Sentinel） | `ddc-probe.lock`：DDC 操作前写入、正常结束删除；启动时发现残留即判定上次崩溃，把该显示器永久降级为 Fast |
| 双段节流（Leading + Trailing） | 每显示器独立计时：立即写一次，窗口内重复请求合并成最后一个值，到窗口末尾再写一次 |
| 受管主题(Managed Theme) | V1 不生成受管 `.theme`;直接读取用户指定的 `.theme` 并应用其壁纸 / 强调色 |
| `IThemeManager2` | 未文档化 COM(CLSID `9324da94-50ec-4a14-a770-e90ca03e7c8f`);**当前未使用**,主题改走 `ThemeFileService` 直写注册表 + 壁纸 + 强调色 |
| 降级路径 | `IThemeManager2` 失败时：直接写两个 `Personalize` 键 + 广播 |
| 激进的 DWM 刷新 | 当前未实现;广播失败只做一次 250ms 重试 |
| `IgnoreBackground` | `ThemeApplyFlags` 之一；不涉及壁纸的切换必须带上，否则壁纸会重新加载而闪烁 |

## 内屏背光写入（WMI 不可信）

内屏走 `WmiMonitorBrightness`，但它的<b>返回值和无条件回显都不可信</b>。

实测（2026-10-29，BOE NE153QDM-NZ1）：

| 事实 | 后果 |
|---|---|
| `WmiSetBrightness` 无条件回显成功，写什么 `CurrentBrightness` 立刻读回什么 | **不能用它判断写入是否生效** |
| 真正落地的值在电源方案 `VIDEONORMALLEVEL`（GUID `aded5e82-…`） | 校验必须读这个 |
| 系统对高频写入有节流，快速拖动后最后一次常被丢弃 | 落地值停在倒数第二个 |
| 进入卡住状态后 WMI 任何方法都无效（重写、写相邻值、`WmiRevertToPolicyBrightness`、`WmiSetALSBrightnessState` 都试过） | 只能用 `powercfg` 救 |

**症状**：拖到 100 时偶尔停在 95 或 80；拖到中间值看不出来（相邻值差别小）。
修复前实测 7/15 失败。

**修复**：`WmiBrightness.TrySet` 的顺序是

1. 直接 `PowerWriteACValueIndex` + `PowerWriteDCValueIndex`(AC / DC 都写)
2. `PowerSetActiveScheme` 激活方案(只写索引不激活,背光不动)
3. 轮询电源方案值确认真的落地,最多 3 轮
4. 任一写入失败(含 DC)都算失败,避免拔电源后跳回旧值

不再调用 `WmiSetBrightness`:它对策略层无效,只会造成「看起来成功」的假象。

修复后实测 20/20、10/10、10/10 全部正确落地，兜底平均在第 1 次尝试就触发。

代价：每次写入最多多花约 600ms（等落地确认）。但因为拖动时只在松手后提交一次
（见「滑块提交策略」），实际交互不受影响。

## 滑块提交策略（意图 / 提交两段式）

拖动亮度滑块时**不写硬件**，只有松手后才写一次。

两段式：

| 阶段 | 方法 | 做什么 |
|---|---|---|
| 拖动中（每帧） | `BrightnessHub.SetIntent` / `SetIntentAll` | 只写 `App.Settings.Brightness`，不碰硬件 |
| 松手后（debounce 200ms） | `BrightnessHub.Commit` / `CommitAll` | 把最终值下发硬件，再 flush 一次 |

参考实现（三个项目一致）：

| 项目 | 做法 | 间隔 |
|---|---|---|
| PowerToys `powerdisplay` | `SliderCommitScheduler`，每次值变化重置定时器 | 200ms debounce |
| Twinkle Tray | `syncBrightness`，定时器轮询 + `levelsChanged` 标记 | 500ms |
| BetterScene | 同上 debounce | 200ms |

**为什么必须这样做**：一次 DDC 写入约 60ms、WMI 约 30ms，而拖动每秒产生
60 帧。每帧下发会让 App 侧的命名管道堆满；`StreamWriter.WriteLine` 在缓冲区
满时阻塞，而它持着发送锁——**一台屏的写入洪水会把另一台堵在后面**。
实测症状：拖动时外接屏连续两秒不动，内屏却在跟。

例外（这些是点按，不是拖动，必须立即写）：滚轮、快捷键、OSD 按钮、
外部控制接口命令。

**值没变也要排程提交**。滑块 setter 里如果写成
<c>if (_level == clamped) return;</c> 直接早退，会漏掉一个真实场景：
拖到 100 后硬件被别的途径改掉了（系统亮度条、快捷键、显示器实体按键），
而 `_level` 仍是 100。这时再拖到 100，滑块送来的还是 100，
被判定为「没变化」而不排程，硬件就永远停在别的值上。

表现很有迷惑性：**只有拖到头不生效，拖到 99 以下都正常**——因为拖到中间时
值每帧都在变，每次都会排程；拖到头时值被夹在 Maximum 上恒定不变。
提交本身是幂等的，多写一次无害，所以早退分支里也要排程。

## 亮度 VCP 解析
亮度到底写哪个 VCP，是这台机器上踩过最深的坑，单独说明。

| 代码 | 含义 | 能否作为亮度候选 |
|---|---|---|
| `0x10` | 标准亮度（MCCS） | 是，首选 |
| `0x13` | 部分面板把背光放这里 | 是 |
| `0x6B` | 少数型号的私有亮度码 | 是 |
| `0x12` | **对比度** | **绝对不行** |

早期版本把 `0x12` 也列进了候选，结果是：`0x10` 偶发读失败时（DDC 抖动、
显示器正忙），探测一路落到 `0x12`，此后所有「设亮度」全写进对比度。
界面读数、设置记录、日志全部显示正常，只有背光纹丝不动——最难排查的一类故障。

两条硬规则：

1. **`0x12` 永不进候选**。探测全部失败时保持 `0x10` 并记日志，
   不要为了「总能找到一个」而降级到别的控制项。错误映射比失败更糟：
   失败会暴露，错误映射会静默固化。
2. **探测必须重试**。DDC 的 Get 失败不等于「这个 VCP 不存在」。
   每个候选失败后立刻重试（间隔 1×、2×、3× 基础间隔，共 3 次），
   再换下一个候选。不重试的话，一次抖动就会改变映射关系。

实现见 `BrightnessVcp`（候选与重试策略，公开可测）与
`DdcOperations.DetermineBrightnessVcp`（实际调用）。

排查方法：`bsctl brightness read` 对比意图值与硬件值。不一致就说明
写入没落地。对比度被污染的表现是 `0x12` 的值等于你设的亮度值
（用 `bsctl display vcp get --code 0x12` 查）。

## 迷你面板落位（锚点必须是用户操作点）

面板出现在哪块屏，取决于**用户在哪块屏点的**，不是窗口当前在哪块屏。

- 定位一律用 `DisplayArea.GetFromPoint(光标)`，禁止 `GetFromWindowId` / `MonitorFromWindow`。
- 锚点在**转为可见的那一刻**采集（`Toggle()` / `Show()`），不在窗口构造时。
- 所有落点计算走同一个入口（`ComputeTargetRect()`），漏一处就会出现「偶尔弹错屏」。
- **预热阶段绝不计算最终落点**：那时窗口在 `(-32000,-32000)`，按窗口位置解析会落到离假坐标最近的屏（副屏在主屏左侧/上方时就是副屏），并自我强化、永久锁死。预热只测高度，结束时把窗口停回已算好的 `_targetRect`。
- 还没有锚点时落到**主屏**，不能落到 `(0,0)`——主屏不一定包含原点。
- 尺寸按**目标屏自己的 DPI** 换算，不能拿主屏 DPI 算所有屏。
- 按显示器缓存任务栏句柄时，**必须带上显示器矩形做校验位**；`IsWindow` 只能证明句柄有效，证明不了还是同一块屏。

## 关键约束（硬性）

1. **不提权**。全程 HKCU + 用户级主题文件 + 用户级命名管道。manifest 里不写 `requestedExecutionLevel`。开机自启走 `HKCU\...\Run`。
2. **DDC 调用不得在主进程**。全部在 `BetterScene.Displays` 内，且该进程内也是串行队列。
3. **不得阻塞 UI 线程**。主题 COM 调用放专用 STA 线程；显示器读写全异步。
4. **熄屏时不写 DDC**。显示器真正关闭（会话不在 Present）时拒绝任何 DDC 写入，否则可能导致唤醒失败。
5. **广播必须用 `SendMessageTimeoutW`**，禁止 `SendMessage` / `PostMessage`。挂起窗口会卡死整个切换。
6. **不搬 GPL 代码**。`Windows-Auto-Night-Mode` 是 GPL-3.0，只能参考协议与思路；`twinkle-tray` 是 MIT，可参考实现。
7. **不写注释**（除少数必要的平台行为说明）。

## 关键数值（设计目标）

| 指标 | 目标 |
|---|---|
| 冷启动到托盘可见 | < 1.5s |
| 托盘左键到面板可见 | < 150ms（窗口常驻 + cloak） |
| 亮度滑杆响应 | UI 立即跟随，写入按双段节流 |
| 明暗切换总耗时 | < 3s（含 DWM 刷新兜底） |
| 常驻内存 | Host + Displays < 120MB，App 隐藏时 < 150MB |
| DDC 最小写入间隔 | 默认 500ms，可选 100–2000ms |

## 项目结构

```
BetterScene.slnx
├─ src/BetterScene.App/        WinUI 3 UI 进程
├─ src/BetterScene.Host/       常驻核心进程
├─ src/BetterScene.Displays/   显示器工作者进程
├─ src/BetterScene.Core/       共享：协议、配置、日志、注册表、主题文件
└─ build/                      打包脚本
```

## 参考来源

- `E:\Code\momomi` — 托盘、迷你面板、窗口外壳、主题跟随（本产品直接复用）
- `E:\Code\sox` — 材质引擎、卡片、热键、单实例、自更新
- `E:\Code\参考\twinkle-tray` — DDC/CI 全部实现细节（MIT）
- `E:\Code\参考\Windows-Auto-Night-Mode` — 明暗切换协议与流水线（**GPL，仅参考思路**）
