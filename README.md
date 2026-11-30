# M30TestApp.V2

M30 压力传感器测试上位机（WPF .NET 8 + MVVM）。从原 WinForms ASLab 程序重写，保留全部测试逻辑与设备指令协议。

当前版本 **v1.2.54** ｜ 自包含 win-x64 单文件发布 ｜ 默认深色主题

## 快速开始

```powershell
dotnet build M30TestApp.V2.sln
dotnet run --project src/M30TestApp.Wpf/M30TestApp.Wpf.csproj
```

输出 EXE：`src/M30TestApp.Wpf/bin/Debug/net8.0-windows/M30TestApp.V2.exe`

> 现场部署用 `build/package-self-contained.ps1` 出的自包含 zip，解压即用，不需要装 .NET 运行时。

## 解决方案结构

```
M30TestApp.V2/
├── src/
│   ├── M30TestApp.Core/         无 UI 类库
│   │   ├── Common/              路径、日志、全局偏好、设备总线
│   │   ├── Config/              IniFile / CommandDictionary / SlotTable / StationProfile /
│   │   │                        TestPlan / PlanCatalog / DmmAutoChannelConfig / VisaScanner
│   │   ├── Devices/             IDevice 抽象 + Sim/* 模拟 + Hw/* 真实驱动 + DeviceFactory
│   │   ├── TaskScript/          TaskScript / TaskRunner / 内置 Action 集合
│   │   ├── Data/                DataMatrix / MetricsCalculator / TestCheckpoint
│   │   ├── Net/                 StationReporter（站点心跳上报）
│   │   └── TestSession.cs       上层 Facade：组装设备、运行脚本、导出 CSV
│   └── M30TestApp.Wpf/          WPF UI
│       ├── Themes/              Light.xaml / Dark.xaml / ThemeHelper（换肤只改这里）
│       ├── Mvvm/                ViewModelBase / RelayCommand / DeviceConfigSet
│       ├── ViewModels/          Main / TestRun / LongTerm / QuickTest / Manual / Config /
│       │                        Slots / Log / RunSetup / Settings
│       ├── Views/               各页面 + DataMatrixGrid / LongTermMatrixGrid /
│       │                        SlotSheetView / 各种面板窗口
│       ├── Services/            SelfUpdater（应用内自动更新）
│       ├── Strings/             zh-CN / en-US 界面字符串
│       ├── Web/sheet/           x-spreadsheet（离线打包的电子表格引擎）
│       └── MainWindow.xaml      顶栏 + 左侧分组导航 + 内容区 + 状态栏
├── build/
│   ├── package-self-contained.ps1   出包（dotnet publish + 打 zip）
│   └── publish-release.ps1          发 Release（GitHub + Gitee，单渠道失败不阻断）
├── setting/
│   ├── 工位对应表.csv
│   └── TestConfig/              测试方案目录（根目录 + 一层子目录都算方案）
│       └── M30测试/             20 个传感器型号 ini
├── samples/setting/             初始配置模板（构建时复制到 bin/setting/）
│   ├── Command.ini              指令字典（多型号 SCPI / 串口模板）
│   ├── Setting.ini              设备地址 + 后端 SIM/HW + 偏好
│   ├── TestConfig/              方案模板
│   └── 工位对应表.csv
├── docs/                        架构说明 / 测试流程 / 万用表自动测试方案
├── server/                      【已废弃】旧多设备总控制台（Python + systemd），仅存档
└── M30TestApp.V2.sln
```

## 界面结构

主框架：顶栏 52px + 左侧 168px 分组导航 + 底部状态栏 28px。启动落在**工位表**页。

| 分组 | 页面 |
| --- | --- |
| 测试任务 | 自动测试 / 长期稳定性 / 快速测试 / 手动调试 |
| 生产管理 | 工位表 / 运行日志 |
| 系统 | 系统配置（方案 / 接口设置 / 温度采集 / 气路与参数 / 压力指令 / 设备 / 指令 / 工位 / 测试流程 / 版本信息 / 系统设置） |

点测试任务里的任一项会开**独立任务窗口**并隐藏主窗（主窗留在工位表），关掉任务窗才恢复。运行中禁止切页、改配置。

标题栏右侧有设备模式徽标：`SIM 模拟`（琥珀）/ `真实设备`（绿色）。

## 支持设备

| 类型 | 型号 | 协议 |
| --- | --- | --- |
| 压力控制器 | FLUKE-7250 / FLUKE-6270 / WIKA-CPC8000 | GPIB (VISA) |
| 烘箱 | GWSEBWT1670 / GWNMC2000 | RS-232 串口 |
| 数字万用表 / 切换单元 | Keysight-34970A / Keysight-DAQ973A | **GPIB 或 USB** (VISA) |
| 采集卡 | M30-DAC | RS-232 串口 (Modbus) |
| 电源 | ADCMT-6146 | GPIB (VISA) |
| 通道板卡 | Board | RS-232 串口 |

**DAQ973A 两种接法**（配置 → 设备 → DAQ973A）：

- GPIB：总线下拉选 `GPIB0`~`GPIB3`，地址号填 `12` → `GPIB0::12::INSTR`
- USB：总线选 `USB0`，「VISA 地址」列直接粘整串 → `USB0::0x2A8D::0x8601::MY59018500::0::INSTR`
- 「扫描仪器」按钮会自动枚举 GPIB + USB 上的仪器，识别到 973A 填入空地址（不覆盖手填值）

所有设备支持 SIM（模拟）和 HW（真实硬件）两种后端，在「配置 → 系统设置 → 行为」手动切换（需管理员密码），**不会因硬件失败自动转 SIM**。

## 工位表

工位表用**电子表格控件**（x-spreadsheet，离线打包在 `Web/sheet/`，MIT 许可）：

- Excel 式：单元格选中 / 双击编辑 / 右键菜单 / 行列标尺
- `Ctrl+C` / `Ctrl+V`：从 Excel 复制一片直接粘贴，行列按原样铺开
- `Ctrl+D` 向下填充 / `Ctrl+R` 向右填充，带智能递增（`Slot1 → Slot2`、`#1_1 → #1_2`）
- 工位列（A 列）锁定为主键，粘贴和填充都跳过
- 改完 350ms 自动落盘

**兼容模式**：机器没装 Microsoft Edge WebView2 运行时时，程序自动切到 WPF 兼容表格 —— 14 列照常显示、可直接改、改完照样保存，只是没有整片粘贴和拖动填充。装好运行时重启即恢复完整功能。

数据安全闸门（三次事故后加的）：读回全空 / 序列号大面积清空 / 序列号变成工位号 → 拒绝回写。

## 内置传感器型号（20 个）

| 型号 | 量程 (kPa) | 压力类型 | 精度 |
| --- | --- | --- | --- |
| Sample | 0 ~ 100 | 表压 | 0.0001 |
| M30-HPT-HP-M1.1-M3.0-G20 | 0 ~ 1100 | 表压 | 0.1 |
| M30-HPT-MP-k100-k400-G20 | 0 ~ 100 | 表压 | 0.005 |
| M30-HPT-MP-k47.6-k100-D05 | 0 ~ 47.6 | 表压 | 0.01 |
| M30-HPT-LP-K11.1-K10-D05 | 0 ~ 10 | 差压 | 0.01 |
| M30-HPT-LP-K4.4-K2.0-D05 | 0 ~ 2 | 差压 | 0.01 |
| M30-HPT-MP-K100-K500-A08 | 5 ~ 100 | 绝压 | 0.01 |
| D2-FS-M30-MP-K35-K100-D05 | 0 ~ 35 | 差压 | 0.01 |
| M30-HPT-MP-k100-k100-G20 | 0 ~ 100 | 表压 | 0.005 |
| M30-HPT-HP-M5.6-M20-G20 | 0 ~ 1100 | 表压 | 0.01 |
| M30-HPT-MP-k189-k500-D05 | 0 ~ 189 | 差压 | 0.1 |
| M30-HPT-MP-K36.1-K130-A08 | 2 ~ 36.1 | 绝压 | 0.01 |
| M30-HPT-MP-K29.4-K25-A08 | 2 ~ 25 | 绝压 | 0.01 |
| M30-HPT-HP-M1.1-M3.0-D05 | 0 ~ 1100 | 差压 | 0.1 |
| M30-HPT-MP-k100-k400-G20-H | 0 ~ 40 | 表压 | 0.1 |
| M10-40K | 0 ~ 40 | 差压 | 0.01 |
| m10-10k | 0 ~ 10 | 差压 | 0.01 |
| m10-2k | 0 ~ 4 | 表压 | 0.1 |
| m10-a100k | 5 ~ 100 | 绝压 | 0.01 |
| M10 | 5 ~ 400 | 绝压 | 0.1 |

每个型号均包含完整的性能指标限值（Offset / Span / Linearity / TCO / TCS / TCR / THO / THS / PressureHysteresis / CT）。

**方案管理**：`TestConfig` 下根目录和一层子目录的 `*.ini` 都是方案，界面用单一「方案」下拉（显示「文件夹/型号」）。新建方案会立刻落盘，建完自动出现在自动测试的下拉里。

## TaskScript 语法

```
模块:动作[,参数1[,参数2...]]|模块:动作...
```

| 模块 | 动作 | 说明 |
| --- | --- | --- |
| `Initial` | `Pressure` / `Temp` / `Board` / `DMM` / `CommuTest` | 设备初始化 / 通讯自检 |
| `DAQ` | `ClearData` / `TestType,<type>` / `Down` | 清空采集矩阵 / 标记类型 / 下电 |
| `TP` | `SetPressurePoint,<idx>` / `SetTempPoint,<idx>` / `Vent` / `ReturnRoomTemp` / `StopTemp` | 测试点切换（表压/绝压/差压自动切换） |
| `Read` | `R` / `UT` / `Usign` / `Usource` / `Isource` / `DMMSample` | 按工位采样并写入矩阵 |
| `Run` | `PerformanceTest` | 完整性能测试流程（温度 × 压力 × 工位全自动） |
| `Save` | `TestData` | 导出 CSV |
| `Cal` | `Test` | 指标计算（Offset/Span/NL/TCO/TCS/TCR/THO/THS/PH/TCT） |

## 功能特性

- **自动测试**：温度点 × 压力点 × 工位全自动，顶部阶段行实时显示（保温中 / 加压中 / 保压中 / 采集中）+ 大号进度百分比
- **长期稳定性测试**：独立 60 工位映射，长时间连续采集
- **快速测试**：Usig 三压点（0/50/100%）+ Span/NL 判定，不开烘箱
- **手动调试**：压力控制、烘箱温控、阀门、单工位/批量采集、1KHz 频率测试、973 通道直测
- **万用表自动测试**：3 台 DAQ973A（GPIB 或 USB）× 每台 18 工位 = 54 工位可选；
  每温度点顺序为 断电 → 测电阻 → 上电 → 正扫压 → 反扫压 → 断电 → 读温度
- **压力类型**：表压 / 绝压 / 差压，方案级默认 + 单点覆盖；压力值支持小数（47.6 kPa）
- **断点续测**：以温度点为单位，续测从该温度点第一个压力点重测（更早温度点数据保留）
- **主题**：深色 / 浅色一键切换，默认深色；全部颜色集中在 `Themes/Dark.xaml` + `Light.xaml`
- **扫码枪录入**：「配置 → 工位」页支持工位序列号批量扫码录入
- **最多 256 工位**
- **应用内自动更新**：GitHub 优先、Gitee 备用

## 发版流程

版本号单一来源：`Directory.Build.props` 的 `<Version>`（csproj 不重复声明）。

```powershell
# 1. 改版本号（Directory.Build.props）+ build/publish-release.ps1 里的 $releaseNotes
# 2. 提交并打 tag
git add -A; git commit -m "vX.Y.Z: ..."
git tag -a vX.Y.Z -m "vX.Y.Z: ..."

# 3. 先推仓库（顺序不能颠倒：先 main + tag，再发 Release）
git push gitee main; git push gitee vX.Y.Z
git push origin main; git push origin vX.Y.Z

# 4. 出包 + 发 Release（脚本读 Directory.Build.props 的版本号，上传 zip 到两个平台）
powershell -File build/publish-release.ps1
```

注意事项：

- **先推 tag 再发 Release**。GitHub Release API 在 tag 不存在时会按默认分支 HEAD 自动建 tag，
  导致 Release 指向旧 commit。
- 出包前先删掉 `artifacts/release/publish-win-x64`（脚本会重建，残留文件会混进包里）。
- 所有 `.ps1` 必须存成 **UTF-8 with BOM**，否则 PS 5.1 按 GBK 解码中文注释会报「意外的标记 }」。
- 本机 GitHub 推送走 Clash（`127.0.0.1:7897`）；Clash 不通时改用直连，并清掉环境代理变量。
- 两个渠道的令牌分别放在 `artifacts/.reltok_gh`、`artifacts/.reltok_gitee`（已 gitignore）。

## 常见问题

| 现象 | 原因 / 处理 |
| --- | --- |
| `HRESULT = 80040012` | VISA 找不到资源：驱动没装、仪器没上电、地址写错。看顶栏徽标是「真实设备」还是「SIM 模拟」 |
| USB 接的 973 一发指令就报错 | v1.2.53 已修（VISA 终止符未使能）。升级到最新版 |
| 工位表区域只显示一行提示 | 没装 WebView2 运行时，已切兼容表格（v1.2.54 起）；装运行时后重启恢复完整功能 |
| 新建的方案在自动测试下拉里没有 | v1.2.52 已修（新建未落盘）；升级后重新新建一次 |
| 深色主题下工位表是白板 | v1.2.50 已修（canvas 颜色跟随主题） |

报错时优先看 `log\run-日期.log`：设备相关的行会带 `DMM` / `VISA` / `设备错误队列：` 前缀。

## 更新日志

### v1.2.54（2026-11-30）
- 没装 WebView2 运行时的机器，工位表自动降级为兼容表格（能看能改能保存）

### v1.2.53（2026-11-30）
- 修复 USB 接法的 973 一发指令就报错：VISA 会话显式设置终止符（GPIB 靠 EOI，USB 没有）
- 采集失败时日志附带设备自己的 SCPI 错误队列（`SYST:ERR?`）

### v1.2.52（2026-11-30）
- 修复新建方案未落盘，自动测试下拉里看不到新方案
- 修复子文件夹里的方案删不掉

### v1.2.51（2026-11-27）
- DAQ973A 支持 USB 接法：总线下拉新增 `USB0`，VISA 地址可直接粘贴整串
- 「扫描 GPIB」改名「扫描仪器」，同时枚举 GPIB 和 USB

### v1.2.50（2026-11-27）
- 深色主题下工位表不再是白板：单元格 / 行列标题 / 网格线 / 滚动条全部跟随主题
- 程序里切深浅色，工位表自动重载换肤，数据不丢

### v1.2.49（2026-11-26）
- 工位表换成电子表格控件（x-spreadsheet）：Excel 式编辑、Ctrl+C/V 批量粘贴、Ctrl+D/R 智能递增
- 数据安全闸门：读回全空 / 序列号大面积清空 / 序列号变成工位号 → 拒绝回写

### v1.2.48（2026-11-25）
- 测试进度按「温度点 × 每温度点采集点」实际推进，不再固定 100%
- 方案可勾选「测试回差」：3 个压力点跑 5 个点
- 采集方式（电路板 / 万用表）移到「配置 → 系统设置 → 行为」

更早的版本见 [Releases](https://github.com/a534686350/M30TestApp/releases)。

## 源码仓库 / 下载

- GitHub: https://github.com/a534686350/M30TestApp
- Gitee: https://gitee.com/hl515/m30-test-app （**现场主力分发渠道**，多数现场环境只有 Gitee 能通）

安装包在各自仓库的 Release 附件里：`M30TestApp.V2-vX.Y.Z-win-x64-self-contained.zip`（约 65 MB，含 .NET 8 运行时）。

> 旧的总控制台（`54.206.27.158`，`server/` 目录那套）已于 2026-10-20 停用，服务器重装后不再部署，代码保留归档。
> 程序内的「站点标识 / 上报」功能代码仍在，将来接新接收端时只需配站点标识和上报地址。

## 待办

- [ ] 指令模板编辑写回 `Command.ini`（当前部分型号仍走内置模板）
- [ ] 流程开关绑定到实际测试逻辑
- [ ] HW 真实设备全流程联调（973 USB / GPIB 双接法都要过一遍）
- [ ] Gitee 检查更新偶发 `403 Forbidden`（限流），现场只有 Gitee 能通时会提示「检查更新失败」
- [ ] 兼容表格补齐整片粘贴（当前只能逐格改）
