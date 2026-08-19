# CHARPlayer

**CHARPlayer** 是一个基于 **C# / .NET 10** 的跨平台控制台字符画视频播放器。它使用 FFmpeg 流式解码视频帧，将每个像素转换为灰度和字符密度，并在终端中以受控帧率播放黑白 ASCII/Unicode 字符画。

项目不捆绑任何视频素材。请仅使用你拥有或获授权使用的视频文件。

## 特性

- **流式帧处理**：通过 FFmpeg 输出 `bgr24` 原始帧，按帧解码、渲染并释放，避免将整段视频预加载到内存。
- **灰度转换**：使用加权亮度公式 `0.299R + 0.587G + 0.114B`。
- **亮部细节增强**：使用伽马扩展查找表与 4×4 Bayer 有序抖动，改善接近白色区域全部坍缩为空格的问题。
- **双字符模式**：默认 ASCII 兼容模式适合未知或旧式终端；可选 Unicode 块元素模式提供更明显的填充层次。
- **无颜色依赖**：不输出 ANSI 颜色转义序列；画面明暗由字符笔画覆盖率表示。
- **减少闪烁**：每帧先在 `StringBuilder` 中构建，再整体覆盖写入控制台。
- **帧率控制**：以 `Stopwatch` 的高分辨率计时进行节拍控制。
- **自适应尺寸**：可自动按视频比例和字符宽高比计算输出高度，也可手动指定宽高。

## 环境要求

| 组件 | 要求 | 用途 |
|---|---|---|
| 操作系统 | Windows、macOS 或 Linux | 运行自包含发布包或从源码构建 |
| FFmpeg | `ffmpeg` 与 `ffprobe` 可执行文件 | 视频解码和视频元数据读取 |
| 终端 | 交互式终端 | 显示覆盖刷新的字符画 |
| .NET SDK | 仅从源码构建时需要 .NET 10 SDK | 编译项目 |

> 自包含 Release 已包含 .NET 运行时，因此最终用户**无需安装 .NET Runtime**。FFmpeg 仍需由用户自行安装，或将 `ffmpeg` / `ffprobe` 放置在程序同目录。

## 快速开始

### 1. 准备 FFmpeg

将下列文件放在 `CHARPlayer` 可执行文件同目录，或安装到系统 `PATH`：

- Windows：`ffmpeg.exe` 与 `ffprobe.exe`
- macOS/Linux：`ffmpeg` 与 `ffprobe`

### 2. 播放视频

```powershell
# Windows PowerShell
.\CHARPlayer.exe "D:\Video\input.mp4" --width 160 --fps 24
```

```bash
# Linux / macOS
./CHARPlayer ./input.mp4 --width 160 --fps 24
```

按 `Ctrl+C` 可安全停止播放。

## 字符模式

CHARPlayer 提供两个互斥的渲染模式。

| 模式 | 参数 | 默认值 | 调色板 | 适用场景 |
|---|---|---:|---|---|
| 兼容 ASCII | `--mode ascii` | 是 | 23 级 ASCII 字符 | 旧式终端、未知代码页、远程终端，或需要最大限度避免乱码时 |
| 增强 Unicode | `--mode unicode` | 否 | 块元素与阴影字符，例如 `▁▂░▃▄▒▅▆▓▇█` | Windows Terminal、现代 PowerShell、macOS Terminal、常见 Linux 终端等 UTF-8 环境 |

Unicode 模式会在启动时显示兼容性提示。若终端字体将块元素显示为方框、问号或乱码，请立即改用 `--mode ascii`。ASCII 模式只输出 ASCII 字符，是兼容性优先的安全回退。

## 命令行参数

```text
CHARPlayer <视频文件> [选项]
```

| 参数 | 说明 |
|---|---|
| `--width <20-2000>` | 输出列数。省略时按当前控制台宽度自动选择。 |
| `--height <10-2000>` | 输出行数。省略时按原视频比例和字符宽高比自动计算。 |
| `--fps <数值>` | 播放帧率，范围为 1–120。默认取原视频帧率与 30 fps 的较小值。 |
| `--ratio <0.2-1.0>` | 单个字符的宽高比，默认 `0.5`。Consolas/Courier 等字体一般可在 `0.45–0.55` 之间微调。 |
| `--mode <ascii\|unicode>` | 字符模式。默认 `ascii`；`unicode` 需要 UTF-8 终端与支持相应字形的等宽字体。 |
| `--ffmpeg <路径>` | 指定 `ffmpeg` 可执行文件路径；`ffprobe` 应位于同目录或系统 `PATH`。 |
| `--loop` | 视频结束后循环播放。 |
| `--max-frames <正整数>` | 最多播放指定数量的帧，便于性能测试。 |
| `--help` | 显示帮助。 |

### 示例

```bash
# ASCII 兼容模式：适合未知控制台环境
CHARPlayer input.mp4 --mode ascii --width 160 --fps 24

# Unicode 增强模式：适合 UTF-8 终端和支持块元素的等宽字体
CHARPlayer input.mp4 --mode unicode --width 220 --ratio 0.5 --fps 30

# 高分辨率实验；请先确认终端可见区域足够大
CHARPlayer input.mp4 --width 2000 --fps 24 --ratio 0.5
```

## 工作原理

每帧处理链路如下：

1. FFmpeg 将视频缩放至目标字符网格，并以 `bgr24` 原始帧写入标准输出。
2. 程序按 `B`、`G`、`R` 三字节读取每个像素，计算灰度：`Gray = 0.299R + 0.587G + 0.114B`。
3. 伽马扩展将高亮区域中的灰度差异映射到更多可见的稀疏字符层次。
4. 4×4 Bayer 有序抖动将量化边界分散在相邻字符单元，减少大面积的突变条带。
5. 灰度查找表映射到当前模式调色板，整帧写入 `StringBuilder` 后一次性覆盖控制台。

终端字符画的实际亮度受终端背景色、前景色、字体字形和字符覆盖率共同影响。推荐根据终端主题选择合适的字符映射方向和模式；本项目默认不强制修改用户终端的颜色主题。

## 从源码构建

```bash
git clone https://github.com/LTTXiaochuan/CHARPlayer.git
cd CHARPlayer
dotnet build -c Release
```

本地运行：

```bash
dotnet run -c Release -- ./input.mp4 --width 160 --mode ascii
```

## 自包含发布

仓库 Release 提供以下目标运行时的单文件自包含构建：

| 发布标识 | 平台 |
|---|---|
| `win-x64` | 64 位 Windows |
| `win-arm64` | Windows on ARM 64 位 |
| `linux-x64` | 64 位 Linux |
| `linux-arm64` | ARM 64 位 Linux |
| `osx-x64` | Intel Mac |
| `osx-arm64` | Apple Silicon Mac |

Linux/macOS 下载后需要赋予执行权限：

```bash
chmod +x CHARPlayer
```

## 项目结构

```text
CHARPlayer/
├── Program.cs          # 视频读取、灰度映射、字符渲染与命令行参数
├── CHARPlayer.csproj   # .NET 10 项目定义与版本元数据
├── README.md           # 项目文档
├── LICENSE             # GNU GPL v3.0
└── .gitignore          # 构建与本地文件忽略规则
```

## 许可证

本项目采用 [GNU General Public License v3.0](LICENSE)（GPL-3.0-only）开源。你可以在 GPL-3.0 的条件下运行、研究、修改和再发布本项目；分发修改版本时须同时遵守其相应的源代码和许可义务。

## 贡献

欢迎通过 GitHub Issue 报告字符映射、终端兼容性、FFmpeg 兼容性和性能问题。提交 Pull Request 前，请确保 `dotnet build -c Release` 无警告通过，并说明测试的平台、终端与字体。
