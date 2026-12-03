# M57 硬件测试工具平台 — 上位机（C# / WPF）

依据《M57硬件测试工具平台软件开发需求规格书》V1.0 开发的 Windows 上位机，覆盖 **EE TEST / 性能测试 / DV-PV** 三类场景，
支持 **M57H 5V** 与 **8M Core** 两款产品通过配置文件切换。

## 目录结构

| 路径 | 说明 |
| --- | --- |
| `src/M57.Core` | 核心类库：通信层、执行引擎、数据层、报告、内置仿真器 |
| `src/M57.App` | WPF 桌面程序（MVVM） |
| `tests/M57.Core.Tests` | xUnit 单元测试 + 基于仿真器的端到端测试 |
| `samples/` | 仿真模式下生成的示例报告（PDF / Excel） |

`M57.Core` 的分层与规格书 2.3 节对应：

- **通信层** `Comm/`：`DoIp`（ISO 13400-2 路由激活 + 诊断报文）、`Uds`（ISO 14229 客户端、27 服务种子密钥算法）、
  `Can`（PCAN-USB FD 适配、ISO 15765-2 传输层、虚拟总线）、`Agent`（TCP JSON 客户端）、`Instruments`（SCPI 电源 / 电流表）
- **业务逻辑层** `Engine/`：执行调度（顺序、失败继续 / 中止、暂停 / 恢复 / 中止）、21 个测试执行器、连接管理
- **数据层** `Data/`、`Models/`：SQLite 结果库、日志文件、`.fk` 工程文件、产品配置
- **插件层**：`profiles/*.profile.json`（一款产品一个文件）+ `ExecutorRegistry`（按键值注册执行器）

## 编译与运行

需要 .NET 10 SDK（Windows）。

```pwsh
dotnet build M57TestPlatform.sln
```

```pwsh
dotnet run --project src/M57.App
```

```pwsh
dotnet test tests/M57.Core.Tests --filter 'Category!=Hardware'
```

### 本机 DV 仿真耐久验证

先构建应用，再用 PowerShell 7 启动六工位耐久验证。默认运行 720 分钟，达到时长后完成当前整轮并正常退出。

```pwsh
./tools/Measure-DvSoak.ps1 -Executable './src/M57.App/bin/Debug/net10.0-windows/FigKey Test Suite.exe'
```

监控脚本为每次运行创建独立目录，保存输入与可执行文件的 SHA‑256、资源采样、应用最终结果、各工位实际计数及原始日志。失败时保留同样的材料，可用 `-OutputRoot` 指定有足够空间的磁盘。达到轮数上限但未达到目标时长、存在业务失败或跳过导致的 `PARTIAL`、关窗或日志刷盘无法确认，都返回验证失败。

时间倍率缩短仿真中的驻留、等待和间隔。耐久报告中的实际进程运行时长以采样和应用时间戳为准。

首次启动会在程序目录下生成 `profiles/8M_CORE.profile.json` 与 `profiles/M57H_5V.profile.json`。
测试结果库与日志位于 `%LocalAppData%\M57TestPlatform`，报告默认保存到 `文档\M57TestPlatform\Reports`。

## 使用说明

测试序列、产品、测试类型都由**表格脚本**（`.xlsx`）决定，界面上没有产品 / 测试类型下拉。

1. **加载脚本**：点击工具栏“加载脚本”选择脚本表格。脚本名、产品和测试类型显示在按钮右侧，左侧测试树按脚本的分组和行的顺序列出全部步骤。
   - 程序目录的 `scripts` 文件夹里为每款产品生成 EE／EMC 的 `_v3.xlsx` 和 DV 的 `_v4.xlsx` 默认脚本（带 CAN 报文示例）。可从「脚本目录」打开。已有脚本保留，旧版本的脚本照常可以加载。
   - 点“编辑脚本”可以直接在程序里改当前脚本并单步发送报文，见下文“脚本编辑与单步调试”。
   - 在 Excel 里改完并保存后，点“重新加载”即可生效（Excel 不用关）。
   - 程序启动和新建工程时默认加载第一款产品的 **EMC** 脚本，默认显示“测试结果”页签。
   - 脚本有格式问题时不会加载，所有问题连同所在的工作表和行号一次列在“执行日志”里。
2. **启动**：点击“▶ 启动”或按 F5，执行脚本里勾选的步骤，结束后自动生成报告。
   - 脚本的 `TestKind` 为 EE / EMC：单 DUT，按顺序执行；可暂停；右键节点可“运行此项”单独跑一步。
   - 脚本的 `TestKind` 为 DV：六工位并行，每轮所有启用的工位各执行一次，全部结束后进入下一轮（见下文）。
   - **循环测试**：填写“测试轮数”和“测试时长（分钟）”，时长支持小数。某项填 0 表示该项不限，至少设置一个上限。到任一上限后完成当前轮并结束。每轮独立入库并按工程设置生成报告。
   - 点击“中止”可请求中止本轮并结束循环。普通 FAIL 按工程失败策略处理，触发失败中止时结束循环。
   - **多选测试项**：在测试树按 Ctrl＋右键逐项选中或取消选中，用 Ctrl＋Shift＋点击或 Ctrl＋Shift＋↑／↓ 连续选中已展开的测试项。松开修饰键后右键已选项，选择「运行选中的 N 项」即可按脚本顺序执行一次。Esc 清除临时多选，「启动」按复选框执行。
3. **序列连接**：EE／EMC 在序列内执行 `CONNECT-AGENT` 和 `CONNECT-ECU`。DV／PV 的 Step 1 包含 ECU 上电和 DoIP 连接。旧 DV／PV 脚本里的 Agent 连接、依赖 Agent 的 CAN 前置信号及其他 Agent 测试项会标为跳过。
4. **参数**：双击测试项打开参数窗口，查看验收标准、编辑参数和超时，点击“应用参数”生效。参数覆盖可随工程保存。重新加载脚本时恢复该脚本的默认选项。
5. **工程文件**：`.fk`（JSON），兼容打开旧版 `.m57test` 工程，可通过另存为生成 `.fk`。工程保存脚本路径、工位配置、勾选项、参数覆盖、Master File、报告目录等。
6. **实时监控**：温度曲线、电压卡片（超限标红）、CAN 负载率、以太网吞吐、CPU / NPU 负载、DDR 带宽，1 Hz 刷新。

### 表格脚本的格式

组织方式沿用客户提供的样板表格（`debug.xlsx`）：`TestGroup` 列出分组，每个分组一张同名工作表、一行一步，指令字典和判定表单独成表。
每份脚本里都有 `Instruction` 说明页。含连接步骤的新版示例位于程序目录的 `scripts` 文件夹。

| 工作表 | 列 | 作用 |
| --- | --- | --- |
| `Config` | Key / Value | `Product` 填产品 id（如 `8M_CORE`），`TestKind` 填 `EE`、`EMC` 或 `DV` |
| `TestGroup` | Part Group / Sequence / TEST? | 分组清单。`TEST?` 打 √ 的分组才加载；`Sequence` 是数字时按数字排序，否则按表格顺序 |
| 各分组表 | Function / Type / Command / Limit(Min.) / Limit(Max.) / Unit / TEST? / Parameter / ID | 一行一步，从上到下执行。行里的 `TEST?` 决定默认是否勾选 |
| `UDS-Diag` | UDS Message / Command / Respond | 指令字典：名字 → 十六进制请求；`Respond` 不为空时响应必须以它开头 |
| `UDS_Judge_F` | UDS Message / UDS DATA / Factor / Offset / Min. / Max. / Unit / Name | 数值判定：实际值 = 原始值 × Factor + Offset，与上下限比较 |
| `UDS_Judge_S` | UDS Message / UDS DATA / Expected Result / Name | 字符串判定；期望值为空时只记录不判定 |

`Type` 支持以下几种（写法沿用样板表格，样板里的 `Jugde` 拼法、`UDS2` 这类带数字的写法同样接受）：

| Type | Command 填什么 | 行为 |
| --- | --- | --- |
| `Item` | 测试项 ID（如 `EE-I2C-01`、`DV-BOOT-01`） | 执行产品配置里已有的测试项，判定条件用它自带的。`Parameter` 列可填 JSON 覆盖参数 |
| `UDS` | 字典里的名字，或直接写 `22 F1 89` | 发一条 UDS 请求，肯定响应即通过 |
| `UDS_Judge_F` | 字典里的名字 | 发请求后按 `UDS_Judge_F` 表取数值判定 |
| `UDS_Judge_S` | 字典里的名字 | 发请求后按 `UDS_Judge_S` 表取字符串比较 |
| `Wait` | 秒数，写 `5` 或 `Wait_5` | 延时 |
| `CAN1` / `CANFD1` / `CANFDB1` | 字典里的名字，或直接写 `0x638:E1 40` | 从 CAN 卡发一帧。CAN = 经典 CAN，CANFD = CAN FD，CANFDB = CAN FD 加速；数字是通道 1~8，不写按通道 1 |
| 上面加 `_Cyc1` ~ `_Cyc5` | 同上 | 周期发送，周期取 `Config` 表的 `Cyc1` ~ `Cyc5`（毫秒，默认 100 / 200 / 500 / 1000 / 2000） |
| 上面加 `_Judge_F` / `_Judge_S` | 字典里的名字 | 等到响应帧后按判定表解析，写法与 UDS 相同 |
| `CAN_CycOff` / `CAN_CycOff1` | 不填 | 停止全部通道（或指定通道）的周期报文 |

CAN 报文步骤的约定：

- **报文写法**：`ID:DATA`，ID 和数据都是十六进制；ID 大于 0x7FF 时按扩展帧发送。CAN FD 数据长度不足固定档位时补 0x00。
- **响应**：指令字典的 `Respond` 留空或填 `/` 表示只发不等。填 `0x701` 表示等这个 ID 的任意一帧；填 `0x701:01 XX XX` 表示数据还要以 `01` 开头，`XX` 处不比较。超过 `Config` 表的 `CanTimeoutMs`（默认 1000 ms）没等到判 FAIL。UDS 的 `Respond` 同样可以用 `XX`。
- **判定表**：CAN 响应的起始字节从 1 开始数，第 1 个字节是响应帧数据的第 1 个字节。指令名可以写成 `Read_Temp for CPU`，同一条指令的多个判定项各占一行，`for` 后面的文字作为显示名称。
- **表名**：指令字典认 `UDS-Diag` 和 `CAN-Diag`，判定表认 `UDS_Judge_F/S`、`CAN_Judge_F/S` 及样板的 `Jugde` 拼法，同时存在时合并使用。
- **CAN 卡**：走“工程设置 → 测试工具”里“CAN 卡 (DoCAN)”选的那块卡。丰柯 FKVCI 用“FKVCI 通道”里填的那台设备，脚本的 CAN1~CAN8 对应它的 1~8 通道；PCAN 对应 `PCAN_USBBUS1~8`。波特率用产品配置的 `canBitrate` / `canDataBitrate`。被电流采集占用的通道不能再用。
- **周期报文在执行结束时自动停止**，CAN 通道随之关闭。
- **DV 六工位并行不支持 CAN 报文步骤**（实机）：CAN 卡通道是各工位共用的。
- **仿真模式**下没有被测件，CAN 响应按 `Respond` 模板回显（`XX` 填 00），用来走通流程、检查判定表的写法；数值判定因此可能 FAIL。
- 样板里的 `CANDBC`、`Voltage`、`Current_N`、`ADO`、`Eth1`、`LvdsSave`、`LIN2` 等类型对应那套设备的专用硬件，带 `Config` 表的 M57 脚本里不支持，加载时会逐条指出。直接加载原有台架工作簿（没有 `Config` 表）时的处理方式见下文“L243 DV 循环测试”。

### 脚本编辑与单步调试

工具栏的“编辑脚本”打开当前脚本（没有手动加载时是默认脚本）。窗口不挡住主界面。

- **编辑**：左侧选工作表，中间直接改单元格。可以上移、下移、插入、复制、删除行，表格最后的空行用来追加。“新建分组”会加一张分组表并在 `TestGroup` 里登记为启用；“删除选中的分组”同时去掉 `TestGroup` 里的行。
- **保存**：写回原文件（Ctrl+S），只替换单元格内容，原有的列宽、颜色和其他工作表不变。`0951`、`10 01` 这类内容保持文本，不会被改成数字。文件正在 Excel 里打开时无法保存。
- **检查脚本**：按加载时的规则检查一遍，问题连同工作表和行号列在下方。“保存并加载”保存后让主界面加载这份脚本。
- **发送选中行**（F5）：把选中的一步单独发出去，下方显示 TX / RX 原始报文、判定表逐项解析的结果（√ / ×）和结论。不入库、不出报告。
  - 分组表里的行按它的 Type 发送；以 `#` 注释掉的行也可以试。
  - 指令字典里的行没有 Type：带冒号的按 `CANFDB1` 发，其余按 UDS 发；判定表里有同名的行就一并解析。
  - 脚本别处有格式错误不影响调试单步。UDS 步骤要先点“连接 ECU”。DV 类型下发到主界面选中的工位。
  - 调试中开始的周期报文会一直发，点“停止周期报文”或关闭窗口时停止。
- 命令行冒烟验证：`--editor 工作表:行号[,行号…]` 打开编辑窗口并依次发送这些行（行号与 Excel 一致），配合 `--shot` 截编辑窗口。

几条约定：

- **注释**：Function、Type 或 Command 以 `#` 开头的行不执行。
- **取数规则 `UDS DATA`**：`格式;起始字节,长度`，如 `Float;4,4`。起始字节**从 1 开始数**，响应的第 1 个字节是服务号（如 `62`），所以 22 服务读回的数据从第 4 字节开始；长度填 0 表示取到末尾。
  格式有 `Byte`（大端无符号整数）、`Float`（大端 IEEE 754，4 或 8 字节）、`Ascii`、`Hex`。
- **同一测试项可以在序列里出现多次**，程序自动在 ID 后面加 `#2`、`#3` 区分。
- 电源、电流、Agent 命令、Ping、DTC、版本核对等能力目前都通过 `Item` 引用已有测试项来用，没有单独的 Type。

### DV / PV 六工位并行

加载 `TestKind` 为 DV 的脚本后，上位机会断开单 DUT 的连接。默认序列按规格书 5.10 节的顺序执行可用步骤，省去由 Agent 注入 CAN 信号的 Step 2。DV／PV 脚本缺失或没有可执行步骤时跳过。

- **工位总览页签**：6 张卡片分别显示 ECU 连接状态、当前步骤、已用时长、轮次、步骤数、进度和结论。
- **工位产品 IP**：在「工程设置 → DV 工位产品 IP」里逐个工位填写。留空时使用产品配置，实机并行运行时各启用工位必须互不相同；地址重复或格式错误时卡片里当场提示。
- **批量运行**：点击「启动」或按 F5，所有启用工位并行执行勾选项。点击「中止」后，已启动的共享电源操作会先收尾。
- **选中项运行**：选中已启用的工位，再右键运行单项或多选项。参数弹窗可运行当前项。结果按工位独立入库，可手动导出报告。此模式下 Step 1 只检查已上电 ECU 的 DoIP，电流扫描标为跳过。共享电源操作通过批量序列运行。
- **查看工位**：从窗口顶部的「查看工位」下拉框或工位总览卡片切换。测试树、结果页、监控页和报告导出跟随所选工位。
- **日志**：“执行日志”有“工位”列；共享电源的日志标为“电源”。
- **进度与结论**：工位进度和底部总进度都取时长比例与累计轮次、步骤比例中较大的一项。底部汇总启用工位的已完成步骤数，批次按计划结束后显示 100%，手动中止保留已完成进度。
- **报告**：每个工位各出一份，文件名末尾带 `_工位N`，表头写明测试类型和工位。
- **共享电源的规则**：上电只做一次；Step 10 的电流扫描要切换电压，会影响所有工位，所以等仍在运行的工位都到达该步骤后统一做一次；
  一台电源只能测到总电流，按“单台规格 × 供电工位数”判定，并记录折算的单工位平均值；中途结束的工位不会让其他工位一直等。
- **仿真故障注入**：DV 类型下只注入到开始运行时选中的那个工位，可用来演示“个别工位 FAIL、其余 PASS”。

命令行演示 / 冒烟验证（仿真模式下加载脚本、点一次“启动”并截图）：

```pwsh
& "./src/M57.App/bin/Debug/net10.0-windows/FigKey Test Suite.exe" --demo dv --shot shot.png --exit
```

`--demo` 取 `dv`、`ee`、`emc` 时加载当前产品对应的默认脚本；加 `--script 脚本.xlsx` 则加载指定脚本。
`--tab N` 指定截图时显示的页签（0 执行日志、1 测试结果、2 实时监控、3 工程设置、4 历史记录、5 工位总览）。
六工位另有三个参数：`--station N` 选中第 N 个工位，`--disable 2,5` 禁用指定工位，`--inject voltage|temp|dtc|boot|fault` 向选中的工位注入故障。例如：

```pwsh
& "./src/M57.App/bin/Debug/net10.0-windows/FigKey Test Suite.exe" --demo dv --disable 2,5 --station 3 --inject voltage --tab 5 --shot shot.png --exit
```

## L243 DV 循环测试

在现有程序里适配 L243 DV 流程：序列直接读原有台架工作簿，电源循环读循环表，日志按 FigKey TestLog 的格式存放。三份输入都只读，程序不改动它们。

### 操作步骤

1. **加载脚本**：用“加载脚本”直接选原有工作簿（如 `L243-DV_SequenceV1.2 … .xlsx`）。没有 `Config` 表、带 `TestGroup` 和 `CAN-Diag` 的表格按原有台架工作簿处理，产品为 `L243 DV`，测试类型为六工位。
   - 按 `TestGroup` 的勾选和顺序加载，测试树里每个分组一个节点，每一步保留原名称、类型、命令、上下限、单位和来源（工作表、行号）。测试项 ID 形如 `S32G-R004`（工作表 + 行号）。
   - 以 `#` 开头的行不算步骤。
2. **加载循环脚本**：用“加载循环脚本”选循环表（如 `5P-8397.xlsx`）。表内的轮数（`Cycle No.`）会填进“测试轮数”，可以改；实际轮数及来源写进运行计划。
3. **看“循环计划”页**：上半部分是阶段表，下半部分逐步列出实际要执行的准备、工作和休眠步骤，以及缺资料不执行的步骤（所缺资料 + 原因 + 来源行）。准备步骤表和休眠步骤表在这里明确指定，初始选择是工作簿里名为 `Initial` 和 `Sleep` 的表。
4. **启动**：加载了循环脚本时，“启动”按循环表执行；“卸载循环脚本”后回到只执行序列的方式。运行中“循环计划”页顶部显示当前轮次、阶段、目标电压、Work 状态与供电线路、剩余驻留时间和正在执行的测试项。

### 循环规则（2026-11-12 确认）

| 项目 | 做法 |
| --- | --- |
| `Work=ON` | 阶段开始时先执行一遍准备步骤表，然后在驻留期间重复执行工作序列，两遍之间隔一个间隔 |
| `Work=OFF` | 休眠步骤表里第一条静态电流测量（`Current_Q`）之前的步骤执行一次，之后的步骤按间隔重复 |
| 电压与供电线路 | 每一行都按表设置，与 `Work` 无关 |
| 阶段到点 | 等正在执行的测试项完成后再切换，本遍剩余步骤不再执行 |
| `Wait(s)` | 切换后先等待，计入驻留时间 |
| `Cycle` / `Cycle No.` | 组编号 / 这一组阶段的重复次数。只有一组时界面上的“测试轮数”可以覆盖它 |
| `Interval Time(s)` | 表内有值用表内值；为空时用“默认间隔（秒）”，初值 60 |
| 阶段编号 | 按表格原文保留（`1.10` 不会变成 `1.1`） |

### 哪些步骤能执行

| 类型 | 情况 |
| --- | --- |
| `Wait`、`CANn` / `CANFDn` / `CANFDBn`（含 `_Cyc`、`_Jugde_F/S`）、`CAN_CycOff` | 直接执行 |
| `UDS2` / `UDS3`（含 `_Jugde_F/S`） | 台架配置里填好并确认该节点的 DoCAN 参数后执行 |
| `CANDBC` | 台架配置里提供 DBC、且其中有该报文和信号后执行 |
| `Current_*`、`Voltage`、`ADO`、`PWM`、`Relay`、`LIN*`、`LXI_AI`、`Eth*` / `TSN*` / `*iperf` 等 | 没有设备驱动和通道映射，显示“缺资料” |
| `UDS2EOL`、`UDS2BT1`、`CANFDB3_RTC` 等带后缀的类型，`ACAN`、`BCANFDB` | 说明页里没有解释，显示“缺资料” |
| 指令字典或判定表里没有对应行、请求带 `%17S` 占位符 | 显示“缺资料”，原因里写明缺哪一行 |

缺资料的步骤默认不勾选，循环里不执行；单独运行时报错并写明来源行。只要有步骤因缺资料没有执行，循环的总体结论最多是 `PARTIAL`，不会报 `PASS`。

**取数规则**：原有工作簿的判定表从 0 开始数字节（`Read_RTC` 的 `Byte;4,1` 期望 `01`，对应响应 `71 03 03 32 01`），读入时自动换算；本程序自己的脚本格式仍从 1 开始数。指令名前的 `F@` 按大端浮点数解析（这一条是推断，需要和原台架核对）。

### 台架配置 `profiles/L243.bench.json`

工作簿和循环表里没有、只能从台架得到的资料都放在这里，首次使用时自动生成模板（全部未确认）。“循环计划”页的“台架配置”按钮可以打开它，改完点“重新加载”或“刷新计划”生效。

| 字段 | 内容 |
| --- | --- |
| `udsNodes.2` / `udsNodes.3` | UDS2（8775）/ UDS3（8650）的 CAN 通道号、请求 ID、响应 ID、功能 ID、帧长（8 或 64）、填充字节、STmin、P2 / P2\*。`confirmed` 为 `true` 后才执行 |
| `dbc.path` / `dbc.canChannel` | DBC 文件路径、`CANDBC` 步骤监听的通道（默认 1，工作簿没有写明，需要核对） |
| `stations[n].canChannels` | 第 n 个工位上脚本的 CAN1、CAN2、CAN3… 对应的物理通道（如 `FKVCI:0:0`）。实机多工位运行 CAN 步骤前必须填 |
| `stations[n].dut` | 日志里的 DUT 编号，默认 `DUT1` ~ `DUT6` |
| `power.relayAddress` / `power.lines` | 继电器板地址（TCP 文本指令）和 ACC、IG1、VBAT1~4 各自的接通 / 断开指令 |
| `power.normalEnd` / `power.abortEnd` | 正常结束和操作员中止后的输出状态：`powerOutput` 和 `relays` 各取 `Off` 或 `Keep`，默认都是 `Off` |
| `power.confirmed` | 接线映射已在台架上核对。为 `false` 时不允许实机启动循环 |

实机启动循环前，程序先检查程控电源和上述接线映射是否齐全并已确认，缺任何一项都不启动并在执行日志里逐条列出；齐全时弹出核对窗口，列出电压顺序、各线路的指令和结束后的输出状态，操作员确认后才开始。

### 日志

一次启动在数据目录的 `TestLog` 下建一个 `yyyy-MM-dd_HHmmss` 目录，各轮、各工位都写在里面：

| 文件 | 内容 |
| --- | --- |
| `<时间戳>_Info.txt` | 序列和循环表路径、版本、工位与 DUT、计划轮数、开始时间、每次阶段切换（每个工位一行）、结束时间 |
| `ModuleN_N_<时间戳>_Data.csv` | 每个工位一份，结果随步骤完成写入。有判定项的步骤每个判定项一行，带实测值、上下限和单位 |
| `<时间戳>_Fail.csv` | 所有工位的失败行汇总 |
| `<时间戳>_Plan.txt` | 样例之外的附加文件：这次运行的规则、阶段表、实际执行和没有执行的步骤及原因 |

列顺序、时间格式（数据行 `yy/MM/dd HH:mm:ss`，Info 的开始时间 `yyyy-MM-dd HH:mm:ss`、结束时间 `yyyy/M/d HH:mm:ss`）、GBK 编码和 CRLF 换行与 FigKey 样例一致。`Function` 列取 `Initial`（准备）、`Main`（工作）、`Sleep`（休眠）。温湿度、冷却温度和流量没有接入测量来源，目前全部写 `NaN`。

数据目录默认是 `%LocalAppData%\M57TestPlatform`，设置环境变量 `M57_DATA_DIR` 可以指到别处（隔离的仿真验证用）。循环测试不写结果库、不出 PDF / Excel 报告，记录就是 `TestLog` 目录。

### 仿真验证

仿真模式下没有被测件，CAN / UDS / DBC 的响应按判定表生成合格的数据，用来验证阶段顺序、多轮执行、阶段切换和日志格式。“时间倍率（仅仿真）”把驻留、等待、间隔和序列里的延时同比例缩短，实机运行必须为 1。

```pwsh
$env:M57_DATA_DIR = "$env:TEMP\m57-sim"; & "./src/M57.App/bin/Debug/net10.0-windows/FigKey Test Suite.exe" --demo run --script "L243 工作簿.xlsx" --cycle "5P-8397.xlsx" --rounds 2 --timescale 300 --tab 6 --shot shot.png --exit
```

`--cycle` 加载循环表，`--rounds`、`--interval`、`--timescale` 对应界面上的轮数、默认间隔和时间倍率，`--midshot 秒数` 在运行中先截一张图。

## 丰柯测试工具

在“工程设置 → 测试工具”里选择，丰柯工具与原有工具并存，原有调用方式没有改动。仿真模式始终使用内置实现。

| 功能 | 丰柯工具（默认） | 原有工具 | 说明 |
| --- | --- | --- | --- |
| DoIP 诊断 | `FKDoIP`（doip_api v3.5.1） | `Builtin`（内置 DoIP） | 丰柯库支持“绑定本地 IP”，多网卡时可指定出口网卡 |
| CAN 卡（DoCAN） | `FKVCI`（fkvci v5.6.1） | `PCAN`（PEAK） | 通道格式 `FKVCI:设备索引:通道索引`，设备索引 0~15 对应 192.168.201.130~145 |
| 以太网打流 | `FKSwitch`（nwswitch_api v3.4.1） | `PC`（上位机本机 iperf3.exe） | 交换机地址格式 `IP/DUT索引`；由交换机的 DUT 口执行 `iperf3 -c`，被测板上的 iperf3 服务端仍由 Agent 启动 |

- 库文件在 `third_party/fengke/`，编译时复制到程序目录的 `fengke/{fkvci,doip,nwswitch}/`。三个库各带一份 Qt 和 `common_api.dll`，版本不同，不能放进同一个目录。
- 代码在 `src/M57.Core/Comm/Fengke/`：`FkNative`（接口声明）、`FkVciCanAdapter`、`FkDoIpTransport`、`FkSwitchClient`。
- 单个打流测试项可以用参数 `tool`（`FKSwitch` / `PC`）和 `switch` 覆盖工程设置。
- **静态电流采集模块**（`FKCollector`，原有方式为 `SCPI` 电流表）：模块挂在丰柯 CAN 卡的 CAN-FD 总线上，上位机直接解码它的周期报文，不依赖 `bscollector_api.dll`。
  - 报文：CAN ID 0x100 起（第 N 个模块为 0x100 + N），64 字节，每 4 字节一路小端有符号整数；前 32 字节是 8 路电流（µA），后 32 字节是对应的 8 路电压（µV），`0x80000001` 表示该路无效。
  - 每次测量在 300 ms 窗口内取平均。“DUT 路号”从 1 开始；DV 六工位时工位 1 用该路号，后续工位依次 +1，**每个工位按单台规格单独判定**（SCPI 电流表只能判总电流）。
  - 电压切换仍由程控电源完成；没有配置程控电源时 DV 流程的电流步骤会跳过。
  - 采集模块所在的 CAN 卡在“工程设置 → 测试工具”里设置：**CAN 卡 IP** 手动填写（丰柯库只支持 192.168.201.130~145，超出范围当场提示），**采集 CAN 通道**选 CAN1~CAN8（8 通道卡）。工程文件里仍保存为 `FKVCI:设备索引:通道索引`，通道名也接受 `FKVCI:192.168.201.131:7` 这种写法。
  - 实机并行运行前会检查采集设置：通道名无效、启用的工位超出采集路数（DUT 路号 + 工位序号 > 模块数 × 8）、或采集与 DoCAN 诊断占用同一路 CAN 时直接报错。
- **丰柯 DoIP 的连接行为**：库的连接调用不能中途取消，中止或步骤超时时最多要等一次连接超时（默认 3 s 连接 + 3 s 路由激活）才返回；请求失败后会检查链路，产品掉电或断线时工位卡片的 ECU 指示灯随之熄灭。
- **DoIP 访问路径**：上位机 → 打流交换机盒子 → T1 转 TX 盒子 → 产品。T1 转 TX 盒子没有软件接口，按纯硬件转换处理；产品 VLAN、PC 网段由交换机盒子和 PC 网卡配置保证，软件不打 VLAN 标签。
- **每工位独立产品 IP**：在“工程设置 → DV 工位产品 IP”里填写。留空使用产品配置的地址。实机并行运行前会检查启用工位的地址，IP 格式错误或多个工位地址相同时直接报错，因为丰柯 DoIP 库遇到相同的“服务器 IP + 本地绑定 IP + 端口”会断开旧连接。
- 已验证：丰柯 DoIP 库真实加载后连接内置仿真 ECU 跑通诊断；FKVCI 与交换机库能加载并在无设备时正常报错。**未接实物验证** CAN 卡收发和交换机打流。

### 加载 FigKey 序列

在 **Config → Test Sequence** 中选择 FigKey 的 `.json` 或由 FigKey 导出的 `.xlsx`，然后点击刷新。独立调试可从 **Manual** 加载相同格式。SGM8397 序列使用 L243 DV 产品配置。有休眠阶段的序列可配合现有电源表，在 Work=OFF 时先运行休眠准备，再按测量间隔重复休眠步骤。

| 步骤 | 接入方式 |
| --- | --- |
| `Rsu.*` | 通过 UDP 扫描和查询板卡，执行矩阵、负载、DIO、PWM 动作。单路 DIO 写入先读取并保留同组其他输出。 |
| `Can.*` / `CanSignal.Read` | 使用 FKVCI 或 PCAN，支持经典 CAN、CAN FD/BRS、请求应答、周期帧、唤醒和静默判定。DBC 路径可相对于序列或台架文件。 |
| `NetworkSwitch.*` | 使用丰柯打流交换机，通过资源 ID 或工位的 ETH 端口选路，支持命令收发、Ping、TCP/UDP 打流及交换机配置步骤。 |
| `Lin.*`、`Uds.*`、`Visa.*`、`Dmm.*`、`PowerSupply.*` | 使用现有 FKVCI LIN、DoCAN、VISA/SCPI 和仪器入口。 |

现场资源从序列同目录的 `instruments.json` 读取。也可在台架 JSON 中设置 `figKeyResourcesPath`，或在 `stations` 的相应工位中设置同名字段。工位的 `figKeyResourceBindings` 将序列里的资源角色映射到具体 `resourceId`，例如将角色 `MainDmm` 绑定为 `DMM_ST01`。使用 `ethernet` 参数的交换机步骤读取同目录的 `FigKey.Plugin.NetworkSwitch.json`，也可通过台架的 `figKeySwitchTopologyPath` 指定，工位键使用 `ST01` 至 `ST06`。台架文件中的相对路径以台架 JSON 所在目录为基准。

FigKey 的变量、输出映射、初始化、失败取证和收尾随序列加载。停止后仍执行收尾。实机运行会先检查资源映射。各工位使用不同的 CAN/LIN 通道和交换机会话，RSU 与仪器读写按单步或 `Flow.ResourceScope` 串行，供多个工位安全共用。配置了治具 ID 校验的序列在实机运行前需要可用的治具 ID 回读。未知步骤及失败跳转策略在导入时显示具体步骤位置。

仿真 CAN 应答来自 `connection.simResponses`，RSU 广播扫描可用 `connection.simBoards` 的槽位 `position` 和板卡类型 `deviceType` 建模。仿真打流记录指令、端口和完成状态，接收吞吐率来自真实交换机的 iperf3 统计。

## 与下位机 Agent 的协议约定

- 链路：TCP，默认端口 8888；帧格式：**一行一个 UTF-8 JSON，以 `\n` 结尾**。
- 请求 `{id, cmd, params, timeout_ms, timestamp}`；响应 `{id, status, result, error_msg, timestamp}`。
- `status = running` 为中间进度帧（长时压测用），`ok` / `error` 为最终帧。
- 命令名与返回字段见产品配置中各测试项的 `command`、`params`、`limits`，仿真实现见 `Simulation/SimulatedAgentServer.cs`，可作为 Agent 开发的参照。

## 需求文档之间的差异及本实现的取舍

以下取值均写在产品配置 JSON 中，可直接修改，无需改代码。

| 项目 | 规格书 V1.0 | 本实现采用 | 依据 |
| --- | --- | --- | --- |
| 电压 DID 0x0367 长度 | 40 字节 / 10 路 | 64 字节 / 16 路，Byte 40-63 仅记录 | 诊断调查表 internal DID |
| CAM_AVDD_3V3 范围 | 2.700 ~ 3.100 V | 3.15 ~ 3.45 V | DV monitoring 文档；规格书数值与 3.3 V 标称不符 |
| CAM_DOVDD_1V8 范围 | 1.620 ~ 1.980 V | 1.620 ~ 1.980 V | 规格书；DV monitoring 的下限 1.8 V 等于标称值 |
| 温度 DID 0x0366 字节序 | CPU 在 Byte 0-3 | CPU 0-3、NPU 4-7 | 诊断调查表、接口表更正 |
| Boot Counter 长度 | 80 字节、20 种 fail_cnt | 84 字节 = 8 + 19 × 4 | 诊断调查表、DV monitoring |
| 读取 DTC | 0x19 0x02 0x2F | 0x19 0x02 0x09 | DV monitoring、接口表（ECU 仅支持 bit0 / bit3） |
| 主动故障 RID | 0x0A10（每故障 4 字节） | 0x0A42（每故障 24 字节） | 接口表“RID 0A10 已失效” |
| DoIP 路由激活 | “0x0002” | 报文类型 0x0005、协议版本 0x02 | ISO 13400-2 |
| Allowed DTC | 未给出 | 922E54（摄像头未标定） | 接口表、DV monitoring |

## 待现场确认的事项

- **Float32 字节序**默认按大端解析（`diag.floatBigEndian`）。
- **Tester 逻辑地址**默认 0x0E80（文档只给了 ECU 0x0756 / 功能寻址 0xE400）。
- **I²C 从设备地址、总线编号、SPI 设备节点**为占位值，需按原理图核对。
- **DoCAN 的 CAN ID**（`canRequestId` / `canResponseId`）为占位值；PCAN 适配器与 SCPI 仪器代码未连接实物验证。
- **整机电流**规格书中同一电压出现多行不同范围，当前按“工况 1/2/3”逐行判定同一次测量。
- F180 / 0330 / 0331 在当前 ECU 软件版本可能返回 NRC 0x31：F180 参与判定会 FAIL，0330 / 0331 仅记录。
- iperf3 吞吐测试需要在上位机安装 `iperf3.exe`；UART / USB 测试需要在参数 `com_port` 中填写 PC 串口号。

## 第三方组件

CommunityToolkit.Mvvm（MIT）、Microsoft.Data.Sqlite（MIT）、ClosedXML（MIT）、PDFsharp-MigraDoc **6.2.4**（MIT）、System.IO.Ports（MIT）。
PDFsharp 6.5 起改为 AGPL 并带许可证校验，升级前请确认授权。

### 实机判定与离线验证

- 实机有缺少的映射、判定表或测量接口时，步骤会给出缺资料或错误。已实现的仿真行为使用独立的仿真设备，测试日志会标记运行模式。
- 加载已有台架配置保留原文件。新模板的 DoCAN 节点须用台架资料填写并确认。工作簿中的可执行步骤也须具备对应报文、DBC 信号和必要的判定数据。
- 启用 RSU 后，使用台架配置里的 `cardMapIniPath`、`matrixIniPath` 和 `dmmIniPath` 指向现场核实的映射。原厂示例中的重复 Slot 有多套母线分配，应按现场接线填写每个工位。解析器会拒绝有歧义的矩阵映射。Display Relay 在实机模式下供查看。
- 工程的 `Instruments` 可配置电源完成查询 `PowerSupplyCompletionQuery`、错误查询 `PowerSupplyErrorQuery` 和开启输出后的电压回读 `PowerSupplyVoltageReadbackQuery`，以及允许偏差 `PowerSupplyVoltageToleranceV`。请使用设备支持的 SCPI 命令。查询值为空时跳过该项确认。
- 电源与电流表地址支持原有 `IP:端口`（省略端口时使用 `5025`）、标准 VISA 资源名（如 `USB0::…::INSTR`、`TCPIP0::…::INSTR`）和 NI-MAX 中已有的别名（填写 `VISA:别名`，如 `VISA:PSU1`）。使用 VISA 时，本机需安装与应用位数匹配的 VISA 运行库。两栏填写同一资源名或同一个别名时共用一个访问队列。SCPI 指令按仪器型号填写。
- 操作员登记用于记录报告身份。使用 UDS Level 3 时，由现场提供 `M57_UDS_LEVEL3_KEY`，格式为四个 32 位十六进制数。
- 使用实机 SSH 步骤时，在工程中填写用户，并按设备认证要求在本机配置 `M57_LABVIEW_SSH_PASSWORD`。SDK 无法安全解析的凭据格式会明确报错。
- EE／EMC 可使用 Agent。配置 `M57_AGENT_SHARED_SECRET` 时，通信双方须支持基于共享密钥的双向证明。未配置时可连接旧版 Agent，该连接按无鉴权模式运行。DV／PV 跳过 Agent。
- 原表编辑器保存 `.xlsx` 时先生成同目录临时文件，替换成功后保留 `.bak` 文件。`.xlsm` 可用于加载，编辑器会拒绝覆盖保存，以保留宏。
- 默认离线验证使用 `dotnet test tests/M57.Core.Tests --filter 'Category!=Hardware'`。标记为 `Hardware` 的用例依赖原生设备或台架。实机验收另行核对仪器型号和接线。
