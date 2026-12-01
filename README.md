# KataGomo WinUI 3（原生界面实验）

用 C# + WinUI 3 重写的五子棋界面，**直连 KataGo OpenCL 引擎**（GTP over stdin/stdout），
不走浏览器、不走 WebView2、不经过任何桥进程。

当前是 v0.1 内核，覆盖：

- 新局对话框（10–22 路 / 无禁手·六不胜·有禁手 / 执黑执白双 AI / 每步限时）
- 棋盘绘制（木纹底、星位、坐标、渐变棋子、最后一手标记），纯 XAML Shape，无第三方绘图依赖
- 人机对局：落子、AI genmove、悔棋、认输、胜负判定
- 简化禁手（长连 / 双四 / 双三），有禁手规则下黑方落禁手点会被拦下
- 引擎状态与首次 OpenCL 调优提示（最长等 6 分钟）

## 怎么用

1. 下载 CI 产物 `KataGomoWinUI-x64.zip` 解压。
2. 把 Go 版 v2.3 包里的 `katagomo` 目录整个拷到 exe 旁边（引擎、权重、dll 都在里面）。
3. 双击 `KataGomoWinUI.exe`，弹出的就是原生窗口。

没有 katagomo 目录时程序会启动，但右侧引擎状态会提示找不到引擎。

## 和 Go 版的差距（还没搬过来）

- VCF / VCT 算杀、开局库、棋谱库、局面 hash
- 实时分析表（kata-analyze）、visits/s
- 图片皮肤（现在是代码画的木纹底色）
- 旋转 / 翻转 / 屏蔽 / 摆子 / Swap2

这些都在 Go 版实现过，算法部分可以直接翻译成 C#。

## 构建

CI 用 GitHub Actions `windows-latest` 跑：

```
dotnet publish KataGomoWinUI/KataGomoWinUI.csproj -c Release -r win-x64 -o out
```

自包含未打包（WindowsAppSDKSelfContained），不需要装 Windows App SDK 运行时。
