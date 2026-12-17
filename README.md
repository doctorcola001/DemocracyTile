<p align="center">
  <img src="Assets/DemocracyTile.png" width="112" alt="DemocracyTile Icon"/>
</p>

# DemocracyTile // 民主磁贴

> **给超级地球公民以及所有绝地潜兵准备的桌面磁贴，放入超级图标即可进行超级呼叫。**
> **在日常生活中也不要松懈训练。战略配备此次没有时间限制，超级驱逐舰不会离开战场，尽情倾泻火力！** 🫡

**DemocracyTile** 是一款面向 Windows 的《绝地潜兵2》（Helldivers 2）风格桌面战略配备悬浮磁贴（C# WPF / .NET 9）。将桌面的应用快捷方式拖入磁贴，即可像在战场上搓球一样，通过 `Ctrl + 方向键 / WASD` 呼叫你的桌面软件支援！

---

##不想在release页下载？
 -蓝奏云：https://wwaxz.lanzoul.com/idU884k2qnij密码:hj7b【便携版】
 -https://wwaxz.lanzoul.com/iU8DA4k2qqed密码:gknd【安装版】

## 核心特性

- **拖入收纳 · 关闭安全返还**
  - 直接将桌面 `.lnk` / `.url` / `.exe` 快捷方式拖入磁贴，原图标会原地隐藏暂时消失；
  - 关闭磁贴时异步逐项恢复全部超级图标（显示“正在恢复超级图标，坚持住...”撤离恢复界面），零丢失风险；
  - 遇到受保护目录权限限制时自动无缝兜底。
- **原汁原味的四段式“搓球投掷”体验**
  1. **按住 `Ctrl`**：展开战术链路；
  2. **输入方向键 / WASD**：厚重胖箭头灰变白实时点亮，条目下方进度条同步推进，输错闪红重置；
  3. **搓完最后一键**：响起高频升调启动长音，右侧结算耗时，顶部亮绿提示 **“已就绪 — 松开 CTRL 投掷呼叫”**；
  4. **松开 `Ctrl` 瞬间**：播放激光光柱发射声并立刻拉起目标应用！
- **老兵连搓无感防冲突**
  - **方向键（↑↓←→）**：按住 `Ctrl` 全局生效并拦截；
  - **WASD**：支持 **8 秒连搓黄金窗口期**（刚投放应用后无视焦点 0ms 连搓第二个、第三个）、任意界面长按 `Ctrl ≥ 0.22s` 自动接管（日常秒按 `Ctrl+S / Ctrl+W / Ctrl+A` 绝不冲突），以及标题栏 `W` 键全局锁定。
- **悬停齿轮自定义序列 & 战备冷却**
  - 鼠标悬停条目右侧浮现 `⚙` 齿轮，可自由定制 1–8 键无前缀冲突序列；
  - 支持开启最长 **5 分钟（1–300 秒）** 的战备冷却：冷却期间图标覆盖灰色方块并从中心顺时针转圈擦除，剩余 3、2、1 秒自动轻响三声提示音。
- **滚动加分气泡 & 超级地球生涯计分板**
  - 每次成功搓球在桌面中下方浮现全鼠标穿透、不抢焦点的方形战果气泡，展示按键数、耗时与**快速滚动增长**的本次加分；
  - 标题栏 `★` 打开永久保存的生涯计分板，记录总积分、超级地球军衔晋升、最快纪录、平均手速与近期呼叫战绩。
- **原生低延迟多声道音频引擎 & 自定义音效热替换**
  - 基于 Windows 原生 `winmm` 48kHz 立体声多声道混音器，高速连搓绝不吞音卡顿；
  - 支持将任意 16-bit PCM `.wav` 放入程序同目录的 `Sounds/` 文件夹进行热替换：
    - `ctrl_open.wav`：按住 Ctrl 展开声
    - `step_1.wav` / `step_2.wav` / `step_3.wav`（或 `step.wav`）：搓球按键声
    - `deploy.wav`：搓球完成启动长音
    - `laser.wav`：松开 Ctrl 投掷激光声
    - `error.wav`：输错重置提示音

---

## 本地构建与运行

环境要求：Windows 10 / 11 + [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

```powershell
# 编译 Release 版本
dotnet build -c Release

# 运行程序
.\bin\Release\net9.0-windows\DemocracyTile.exe
```

打包独立免安装单文件绿色版（玩家无需预先安装 .NET 运行时）：

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish\DemocracyTile-win-x64
```

---

## 许可与声明

- 本项目源码采用 [MIT License](LICENSE) 开源。
- 本项目为《绝地潜兵2》粉丝向社区创意桌面工具，与 Arrowhead Game Studios 或 Sony Interactive Entertainment 无任何官方关联。
