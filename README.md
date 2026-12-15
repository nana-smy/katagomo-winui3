# KataGomo Studio · WinUI 3 原生外壳

用 C# + WinUI 3 重写的五子棋客户端，**直连 KataGo OpenCL 引擎**（GTP over stdin/stdout）——
不走浏览器、不走 WebView2、不经过任何桥进程。免安装、解压即用，核显（Intel Iris Xe / AMD）可跑。

- 当前：**v2.4 / build 67**，Windows 10/11 x64
- 源码规模：`MainWindow` 约 1400 行，`GtpEngine` 约 550 行，其余为棋盘/规则/算杀/渲染

## 功能

**对局**
- 棋盘 10–22 路，四种规则：自由（长连也算赢）/ 标准（黑长连禁手）/ 连珠（三三、四四、长连禁手）/ 卡罗（六子以上不算赢）
- 执黑 / 执白 / 双 AI；每步限时 1s / 3s / 5s / 10s / 20s / 不限，另可设总用时
- 落子、AI genmove、悔棋、认输、胜负判定、禁手提示与黑方禁手拦截
- 复盘：逐手回看（上一步 / 下一步 / 到当前），复盘时同时回放该手胜率
- 摆子模式：摆黑 / 摆白 / 清除棋子 / 屏蔽点（红叉）
- 旋转、翻转、坐标/手数/禁手点显示开关

**引擎**
- 棋风三档：稳健 `solid`、普通 `normal`、激进 `sharp`（映射到 `cpuctExploration` / `rootPolicyTemperature`）
- 搜索线程、`nnCacheSizePowerOfTwo`、`nnMaxBatchSize`、最大访问数可调
- 首次启动 OpenCL 调优，缓存写到 `%LOCALAPPDATA%\KataGomoStudio\opencltuning\`，之后秒开
- 「应用并重启引擎」热切配置（每个配置组合一个独立进程）

**分析**
- 右侧胜率条（左黑右白对分条 + 外框 + 百分比标在条外）
- 逐手胜率曲线（智子式：logit 压缩刻度 + 50% 中线、10%/90% 参考线、当前手竖线）
- 棋盘上只画候选“点”（最佳点实心、其余小圆点，相邻候选自动去重），名次与胜率在右侧列表
- 当前搜索访问数、黑方胜率、局面分析开关（实时 `kata-analyze`，**默认关闭**）
- 胜率按黑方视角显示（引擎给的是行棋方视角，界面已换算）；五子棋权重的 `scoreMean` 恒为噪声，不再当“目数”显示
- 关闭实时分析时，用「确定性探针」逐手记录胜率：让分析引擎自己对刚落子的局面下一手（1 秒预算），
  只取这一手自己的 `info` 行，避免拿到上一个局面的残留值

**工具**
- 本地算杀：VCF / VCT，纯 C#，不用引擎
- 开局库：按局面 hash 自学习统计（胜/负），可把当前棋谱提交进库、可清空
- 棋谱库：保存 / 载入 / 删除，SGF 生成、复制，支持 SGF 与 `x,y,side` 文本导入
- GTP 命令框：任意命令直发引擎，输出在面板内

**持久化**
- `settings.json`：界面（旋转/翻转/坐标/手数/禁手/深色）、限时、执子、引擎参数与棋风
- `winui.log`（运行日志，含 `timing pos/gen/moves` 与 `[probe]` / `[wr]` 胜率诊断）、
  `engine_stderr.log`（引擎 stderr）

## 目录契约

exe 同目录下需要 `katagomo` 引擎目录：

```
KataGomoWinUI/
├─ KataGomoWinUI.exe
└─ katagomo/
   ├─ engine.cfg
   ├─ engine/gom15x_opencl.exe      # ≤15 路
   ├─ engine/gom20x_opencl.exe      # >15 路
   └─ weights/tworule_20x_b18.bin.gz
```

缺 `katagomo` 目录时程序仍能启动，右侧引擎状态会提示找不到引擎。

引擎启动形如：

```
gom15x_opencl.exe gtp -config <katagomo>\engine.cfg -model <katagomo>\weights\tworule_20x_b18.bin.gz
  -override-config basicRule=FREESTYLE,numSearchThreads=8,nnCacheSizePowerOfTwo=21,
                   nnMaxBatchSize=8,lagBuffer=0.05,homeDataDir=%LOCALAPPDATA%\KataGomoStudio
```

`gom15x` 默认就是 15 路，不必发 `boardsize`。

## 架构与踩过的坑

两个独立引擎进程、两条独立通道：`_engine` 专职走子（`clear_board` / `play` / `genmove`），
`_ana` 专职分析（`kata-analyze` / 探针 `kata-genmove_analyze`）。GTP 是严格的一问一答，
下面每一条都曾是真实故障的根因：

1. **`time_settings 0 {秒} {石子数}` 第三个参数是读秒石子数，必须是整数。** 写成 `0.1` 时引擎回
   `? Expected int for byo-yomi overtime stones`，整条命令被拒，于是每步根本没有时钟、按引擎默认
   预算跑（设 3 秒实际 6 秒）。
2. **`kata-genmove_analyze` 的应答是两行**：先一个空的 `=`，再一行 `play E6`。见到 `=` 就当空应答
   返回，会导致走子被静默丢弃，界面永久卡「等电脑落子」。
3. **发命令前要让管道安静一小段时间。** 抢锁清队列后立刻发命令，上一条迟到的应答会被当成自己的，
   从此应答整体错位一格。
4. **局面缓存 `known == null` 必须整盘重摆。** `PositionAsync` 传 `null` 表示「强制重摆」，若此时
   只往后追加 `play`，引擎盘面会越叠越多子（屏幕 2 子、引擎里还留着上一局十几子），表现为胜率数值
   对不上、AI 对着不存在的棋盘下棋、不堵活三。这是历史上最贵的一个 bug。
5. **`winrate` / `scoreLead` / `scoreMean` 都是行棋方视角**，界面按黑方视角换算（`side == 1 ? wr : 1 - wr`）。
6. **胜率百分比别漏乘 100**：内部存 0~1，显示要 `cur * 100`。
7. **`kata-analyze` 的 `rootInfo` 不是合法参数**，拿不到根值，只能取候选首位近似。
8. `komi` 对 15 路五子棋胜率几乎无影响，不要拿它解释偏差。

## 已知问题

- **后半盘 `visits` 会解析出离谱的大数**（10⁶ 级），`ParseInfo` 的字段走查有错位，曲线尾段与访问数
  不可信，待修。
- **KataGo 权重在 15 路五子棋上评估极不稳定**：同一组权重，一两颗子就能让胜率从 0.99 跳到 0.10。
  AI 一旦自估崩盘就下「放弃式」远点，看起来像「变弱、不堵活三」。计划加一层棋型强制防守
  （活三 / 冲四 / 成四必须先堵）再交给引擎做最终选择。
- GTP 输出面板里 `showboard` 只露前两行（面板高度裁切），核对盘面得用外部 GTP 探针。

## 构建

GitHub Actions `windows-latest`：

```
dotnet publish KataGomoWinUI/KataGomoWinUI.csproj -c Release -r win-x64 -o out
```

自包含、非 AOT（`WindowsAppSDKSelfContained=true`），用户机器不需要装 Windows App SDK 运行时。
每次 CI 产出 tag `build-<run_number>` 与资产 `KataGomoWinUI-x64.zip`（约 67 MB，**不含**
`katagomo` 引擎目录）。

完整免安装包 = CI 产物 + `katagomo` 目录（只保留 `en-us` / `zh-Hans` / `zh-Hant` 三个语言资源），
约 163 MB。

## 与 Go 版 v2.3 的关系

Go 版（Fyne + `katagomo` 引擎 + 桥进程）已完成历史使命。算杀（VCF/VCT）、开局库、棋谱/SGF 的逻辑
已经翻译成 C#；图片皮肤、WebView 与桥进程不再使用，界面全部由 XAML + `BoardRenderer` 代码绘制。
