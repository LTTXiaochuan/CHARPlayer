using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CHARPlayer;

internal static class Program
{
    private const string AsciiPalette = " .,:;irsXA253hMHGS#9B&@";
    private const string UnicodePalette = " ▁▂░▃▄▒▅▆▓▇█";
    private const double HighlightGamma = 1.8;
    private static readonly byte[] Bayer4x4 =
    [
        0, 8, 2, 10,
        12, 4, 14, 6,
        3, 11, 1, 9,
        15, 7, 13, 5
    ];
    private static volatile bool _cancelRequested;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            _cancelRequested = true;
        };

        try
        {
            var options = PlayerOptions.Parse(args);
            if (options.ShowHelp)
            {
                PrintUsage();
                return 0;
            }

            if (Console.IsOutputRedirected)
            {
                throw new InvalidOperationException("该程序需要在交互式控制台窗口中运行，不能将标准输出重定向到文件或管道。");
            }

            var ffmpegPath = ResolveToolPath(options.FfmpegPath, "ffmpeg");
            var ffprobePath = ResolveProbePath(ffmpegPath);
            var videoInfo = ProbeVideo(ffprobePath, options.VideoPath);
            var targetWidth = options.Width ?? GetDefaultWidth();
            var targetHeight = options.Height ?? CalculateHeight(targetWidth, videoInfo, options.CharacterAspectRatio);
            ValidateTargetSize(targetWidth, targetHeight);

            var fps = options.FramesPerSecond ?? Math.Clamp(videoInfo.FramesPerSecond, 1.0, 30.0);
            var profile = CreateRenderProfile(options.CharacterMode);
            var geometry = new FrameGeometry(targetWidth, targetHeight, fps, profile);

            WriteRunSummary(videoInfo, geometry, options);
            if (options.CharacterMode == CharacterMode.Unicode)
            {
                WriteUnicodeModeWarning();
            }
            ConfigureConsole(geometry);

            var originalCursorVisible = TryGetCursorVisible();
            TrySetCursorVisible(false);
            try
            {
                do
                {
                    PlayOnce(ffmpegPath, options, geometry);
                }
                while (options.Loop && !_cancelRequested);
            }
            finally
            {
                TrySetCursorVisible(originalCursorVisible);
                Console.SetCursorPosition(0, Math.Min(geometry.Height - 1, Math.Max(0, Console.BufferHeight - 1)));
                Console.WriteLine();
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("播放已停止。");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"错误：{exception.Message}");
            Console.Error.WriteLine("使用 --help 查看运行参数。");
            return 1;
        }
    }

    private static void PlayOnce(string ffmpegPath, PlayerOptions options, FrameGeometry geometry)
    {
        var filter = string.Create(
            CultureInfo.InvariantCulture,
            $"scale={geometry.Width}:{geometry.Height}:flags=fast_bilinear,fps={geometry.FramesPerSecond:0.###}");
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(options.VideoPath);
        startInfo.ArgumentList.Add("-an");
        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add(filter);
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("rawvideo");
        startInfo.ArgumentList.Add("-pix_fmt");
        startInfo.ArgumentList.Add("bgr24");
        startInfo.ArgumentList.Add("pipe:1");

        using var ffmpeg = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 FFmpeg 进程。");
        var errorTask = ffmpeg.StandardError.ReadToEndAsync();

        var frameByteCount = checked(geometry.Width * geometry.Height * 3);
        var rawFrame = GC.AllocateUninitializedArray<byte>(frameByteCount);
        var frameText = new StringBuilder(checked((geometry.Width + Environment.NewLine.Length) * geometry.Height));
        var framesRendered = 0;
        var startTimestamp = Stopwatch.GetTimestamp();
        var intervalTicks = Stopwatch.Frequency / geometry.FramesPerSecond;

        while (!_cancelRequested && ReadWholeFrame(ffmpeg.StandardOutput.BaseStream, rawFrame))
        {
            BuildAsciiFrame(rawFrame, geometry, frameText);
            Console.SetCursorPosition(0, 0);
            Console.Write(frameText.ToString());
            framesRendered++;

            if (options.MaximumFrames is int maximumFrames && framesRendered >= maximumFrames)
            {
                break;
            }

            WaitForNextFrame(startTimestamp, framesRendered, intervalTicks);
        }

        if (!ffmpeg.HasExited)
        {
            TryKill(ffmpeg);
        }

        ffmpeg.WaitForExit();
        var errorText = errorTask.GetAwaiter().GetResult();
        if (!_cancelRequested && ffmpeg.ExitCode != 0 && framesRendered == 0)
        {
            throw new InvalidOperationException($"FFmpeg 未能解码视频。{TrimForError(errorText)}");
        }
    }

    private static void BuildAsciiFrame(byte[] rawFrame, FrameGeometry geometry, StringBuilder output)
    {
        output.Clear();
        var pixelIndex = 0;

        for (var y = 0; y < geometry.Height; y++)
        {
            for (var x = 0; x < geometry.Width; x++)
            {
                var blue = rawFrame[pixelIndex++];
                var green = rawFrame[pixelIndex++];
                var red = rawFrame[pixelIndex++];
                var gray = (int)((0.299 * red) + (0.587 * green) + (0.114 * blue));
                var dither = Bayer4x4[((y & 3) * 4) + (x & 3)];
                var paletteIndex = Math.Min(
                    geometry.Profile.Palette.Length - 1,
                    (geometry.Profile.ToneLut[gray] + dither) / 16);
                output.Append(geometry.Profile.Palette[paletteIndex]);
            }

            if (y < geometry.Height - 1)
            {
                output.Append(Environment.NewLine);
            }
        }
    }

    private static RenderProfile CreateRenderProfile(CharacterMode characterMode)
    {
        var palette = characterMode == CharacterMode.Unicode ? UnicodePalette : AsciiPalette;
        var name = characterMode == CharacterMode.Unicode ? "增强 Unicode 块元素" : "兼容 ASCII";
        return new RenderProfile(name, palette, CreateToneLut(palette.Length));
    }

    private static byte[] CreateToneLut(int paletteLength)
    {
        var lookup = new byte[256];
        for (var gray = 0; gray < lookup.Length; gray++)
        {
            var normalized = gray / 255.0;
            var expandedDarkness = 1.0 - Math.Pow(normalized, HighlightGamma);
            lookup[gray] = (byte)Math.Clamp(
                (int)Math.Round(expandedDarkness * (paletteLength - 1) * 16),
                0,
                (paletteLength - 1) * 16);
        }

        return lookup;
    }

    private static bool ReadWholeFrame(Stream input, byte[] buffer)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = input.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read == 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }

    private static void WaitForNextFrame(long startTimestamp, int frameNumber, double intervalTicks)
    {
        var dueTimestamp = startTimestamp + (long)Math.Round(frameNumber * intervalTicks);
        while (true)
        {
            if (_cancelRequested)
            {
                throw new OperationCanceledException();
            }

            var remainingTicks = dueTimestamp - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
            {
                return;
            }

            var milliseconds = (int)(remainingTicks * 1000 / Stopwatch.Frequency);
            if (milliseconds > 1)
            {
                Thread.Sleep(milliseconds - 1);
            }
            else
            {
                Thread.Yield();
            }
        }
    }

    private static VideoInfo ProbeVideo(string ffprobePath, string videoPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffprobePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-select_streams");
        startInfo.ArgumentList.Add("v:0");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("stream=width,height,r_frame_rate");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("default=noprint_wrappers=1");
        startInfo.ArgumentList.Add(videoPath);

        using var ffprobe = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 FFprobe 进程。");
        var output = ffprobe.StandardOutput.ReadToEnd();
        var error = ffprobe.StandardError.ReadToEnd();
        ffprobe.WaitForExit();
        if (ffprobe.ExitCode != 0)
        {
            throw new InvalidOperationException($"无法读取视频信息。{TrimForError(error)}");
        }

        var values = output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase);

        if (!values.TryGetValue("width", out var widthText) ||
            !values.TryGetValue("height", out var heightText) ||
            !values.TryGetValue("r_frame_rate", out var frameRateText) ||
            !int.TryParse(widthText, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(heightText, CultureInfo.InvariantCulture, out var height))
        {
            throw new InvalidOperationException("FFprobe 未返回有效的视频宽度、高度或帧率。");
        }

        return new VideoInfo(width, height, ParseFraction(frameRateText));
    }

    private static double ParseFraction(string text)
    {
        var parts = text.Split('/', 2);
        if (parts.Length == 2 &&
            double.TryParse(parts[0], CultureInfo.InvariantCulture, out var numerator) &&
            double.TryParse(parts[1], CultureInfo.InvariantCulture, out var denominator) &&
            denominator > 0)
        {
            return numerator / denominator;
        }

        if (double.TryParse(text, CultureInfo.InvariantCulture, out var value) && value > 0)
        {
            return value;
        }

        return 24;
    }

    private static int CalculateHeight(int width, VideoInfo videoInfo, double characterAspectRatio)
    {
        var imageAspectRatio = (double)videoInfo.Width / videoInfo.Height;
        return Math.Max(1, (int)Math.Round(width * characterAspectRatio / imageAspectRatio));
    }

    private static int GetDefaultWidth()
    {
        try
        {
            return Math.Clamp(Console.WindowWidth - 1, 80, 2000);
        }
        catch (IOException)
        {
            return 160;
        }
    }

    private static void ValidateTargetSize(int width, int height)
    {
        if (width is < 20 or > 2000 || height is < 10 or > 2000)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "输出宽度必须为 20–2000，输出高度必须为 10–2000。");
        }
    }

    private static void ConfigureConsole(FrameGeometry geometry)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var desiredBufferWidth = Math.Min(32766, Math.Max(Console.BufferWidth, geometry.Width + 1));
                var desiredBufferHeight = Math.Min(32766, Math.Max(Console.BufferHeight, geometry.Height + 1));
                Console.SetBufferSize(desiredBufferWidth, desiredBufferHeight);
                Console.Clear();
            }
            catch (Exception exception) when (exception is IOException or ArgumentOutOfRangeException or PlatformNotSupportedException)
            {
                Console.Error.WriteLine("提示：无法自动扩大控制台缓冲区。请手动最大化窗口并选择较小的 --width / --height。\n" + exception.Message);
            }
        }

        try
        {
            if (Console.WindowWidth < geometry.Width || Console.WindowHeight < geometry.Height)
            {
                Console.Error.WriteLine($"提示：当前可见窗口为 {Console.WindowWidth}×{Console.WindowHeight} 字符，小于输出 {geometry.Width}×{geometry.Height}。请缩小字体或降低分辨率，以避免自动换行。");
            }
        }
        catch (IOException)
        {
            // 某些宿主终端不公开窗口尺寸；此时继续播放。
        }
    }

    private static string ResolveToolPath(string? explicitPath, string toolName)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (!File.Exists(explicitPath))
            {
                throw new FileNotFoundException($"未找到指定的 {toolName} 文件：{explicitPath}");
            }

            return Path.GetFullPath(explicitPath);
        }

        var executableName = OperatingSystem.IsWindows() ? toolName + ".exe" : toolName;
        var bundledPath = Path.Combine(AppContext.BaseDirectory, executableName);
        if (File.Exists(bundledPath))
        {
            return bundledPath;
        }

        return executableName;
    }

    private static string ResolveProbePath(string ffmpegPath)
    {
        var executableName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var directory = Path.GetDirectoryName(ffmpegPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            var sibling = Path.Combine(directory, executableName);
            if (File.Exists(sibling))
            {
                return sibling;
            }
        }

        return executableName;
    }

    private static bool TryGetCursorVisible()
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            return Console.CursorVisible;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static void TrySetCursorVisible(bool visible)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            Console.CursorVisible = visible;
        }
        catch (IOException)
        {
            // 在不支持光标控制的宿主中继续处理；程序仍可渲染。
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // 进程已退出。
        }
    }

    private static string TrimForError(string text)
    {
        var normalized = text.Trim();
        return string.IsNullOrEmpty(normalized) ? string.Empty : " " + normalized[..Math.Min(normalized.Length, 500)];
    }

    private static void WriteRunSummary(VideoInfo videoInfo, FrameGeometry geometry, PlayerOptions options)
    {
        Console.Error.WriteLine($"输入视频：{videoInfo.Width}×{videoInfo.Height}，源帧率 {videoInfo.FramesPerSecond:0.###} fps");
        Console.Error.WriteLine($"输出字符画：{geometry.Width}×{geometry.Height} 字符，播放帧率 {geometry.FramesPerSecond:0.###} fps，字符宽高比 {options.CharacterAspectRatio:0.###}");
        Console.Error.WriteLine($"字符模式：{geometry.Profile.Name}（{geometry.Profile.Palette.Length} 级调色板）");
        Console.Error.WriteLine("按 Ctrl+C 可安全停止播放。\n");
    }

    private static void WriteUnicodeModeWarning()
    {
        Console.Error.WriteLine("提示：Unicode 增强模式需要 UTF-8 终端和支持块元素的等宽字体；若出现方框或乱码，请改用 --mode ascii。\n");
    }

    private static void PrintUsage()
    {
        Console.WriteLine("CHARPlayer ASCII 字符画播放器（C# / .NET 10）\n");
        Console.WriteLine("用法：");
        Console.WriteLine("  CHARPlayer <视频文件> [选项]\n");
        Console.WriteLine("选项：");
        Console.WriteLine("  --width <20-2000>      输出列数。默认根据当前窗口宽度自动选择。");
        Console.WriteLine("  --height <10-2000>     输出行数。省略时根据视频比例自动计算，避免形变。");
        Console.WriteLine("  --fps <数值>           播放帧率。默认取源帧率与 30 fps 中的较小值。");
        Console.WriteLine("  --ratio <0.2-1.0>      单个字符宽/高比，默认 0.5。Consolas/Courier 可从 0.45–0.55 微调。");
        Console.WriteLine("  --mode <ascii|unicode> 字符模式。默认 ascii；unicode 使用块元素，需 UTF-8 与支持字形的等宽字体。");
        Console.WriteLine("  亮部映射               默认使用伽马扩展和 4×4 有序抖动，增强接近白色区域的细节。");
        Console.WriteLine("  --ffmpeg <路径>        指定 ffmpeg 可执行文件路径；需同目录提供 ffprobe。");
        Console.WriteLine("  --loop                 视频结束后循环播放。");
        Console.WriteLine("  --max-frames <正整数>  最多播放指定数量的帧，便于性能测试。");
        Console.WriteLine("  --help                 显示本帮助。\n");
        Console.WriteLine("4K 控制台示例（需自行将终端调至足够的字符网格）：");
        Console.WriteLine("  CHARPlayer.exe \"D:\\Video\\input.mp4\" --width 2000 --fps 24 --ratio 0.5");
    }

    private enum CharacterMode
    {
        Ascii,
        Unicode
    }

    private sealed record VideoInfo(int Width, int Height, double FramesPerSecond);
    private sealed record RenderProfile(string Name, string Palette, byte[] ToneLut);
    private sealed record FrameGeometry(int Width, int Height, double FramesPerSecond, RenderProfile Profile);

    private sealed record PlayerOptions(
        string VideoPath,
        int? Width,
        int? Height,
        double? FramesPerSecond,
        double CharacterAspectRatio,
        string? FfmpegPath,
        bool Loop,
        int? MaximumFrames,
        CharacterMode CharacterMode,
        bool ShowHelp)
    {
        public static PlayerOptions Parse(string[] args)
        {
            if (args.Length == 0 || args.Any(arg => arg is "--help" or "-h" or "/?"))
            {
                return new PlayerOptions(string.Empty, null, null, null, 0.5, null, false, null, CharacterMode.Ascii, true);
            }

            string? videoPath = null;
            int? width = null;
            int? height = null;
            double? fps = null;
            var ratio = 0.5;
            string? ffmpegPath = null;
            var loop = false;
            int? maximumFrames = null;
            var characterMode = CharacterMode.Ascii;

            for (var index = 0; index < args.Length; index++)
            {
                var argument = args[index];
                switch (argument)
                {
                    case "--width":
                        width = ParseInt(NextValue(args, ref index, argument), argument, 20, 2000);
                        break;
                    case "--height":
                        height = ParseInt(NextValue(args, ref index, argument), argument, 10, 2000);
                        break;
                    case "--fps":
                        fps = ParseDouble(NextValue(args, ref index, argument), argument, 1, 120);
                        break;
                    case "--ratio":
                        ratio = ParseDouble(NextValue(args, ref index, argument), argument, 0.2, 1.0);
                        break;
                    case "--ffmpeg":
                        ffmpegPath = NextValue(args, ref index, argument);
                        break;
                    case "--mode":
                        characterMode = ParseCharacterMode(NextValue(args, ref index, argument));
                        break;
                    case "--loop":
                        loop = true;
                        break;
                    case "--max-frames":
                        maximumFrames = ParseInt(NextValue(args, ref index, argument), argument, 1, int.MaxValue);
                        break;
                    default:
                        if (argument.StartsWith('-'))
                        {
                            throw new ArgumentException($"不支持的参数：{argument}");
                        }

                        if (videoPath is not null)
                        {
                            throw new ArgumentException("只能提供一个视频文件路径。");
                        }

                        videoPath = argument;
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(videoPath))
            {
                throw new ArgumentException("请提供视频文件路径。");
            }

            if (!File.Exists(videoPath))
            {
                throw new FileNotFoundException($"找不到视频文件：{videoPath}");
            }

            return new PlayerOptions(Path.GetFullPath(videoPath), width, height, fps, ratio, ffmpegPath, loop, maximumFrames, characterMode, false);
        }

        private static string NextValue(string[] args, ref int index, string option)
        {
            if (++index >= args.Length)
            {
                throw new ArgumentException($"参数 {option} 缺少取值。");
            }

            return args[index];
        }

        private static CharacterMode ParseCharacterMode(string value)
        {
            return value.ToLowerInvariant() switch
            {
                "ascii" => CharacterMode.Ascii,
                "unicode" => CharacterMode.Unicode,
                _ => throw new ArgumentException("参数 --mode 仅支持 ascii 或 unicode。")
            };
        }

        private static int ParseInt(string value, string option, int minimum, int maximum)
        {
            if (!int.TryParse(value, CultureInfo.InvariantCulture, out var parsed) || parsed < minimum || parsed > maximum)
            {
                throw new ArgumentException($"参数 {option} 必须是 {minimum}–{maximum} 范围内的整数。");
            }

            return parsed;
        }

        private static double ParseDouble(string value, string option, double minimum, double maximum)
        {
            if (!double.TryParse(value, CultureInfo.InvariantCulture, out var parsed) || double.IsNaN(parsed) || parsed < minimum || parsed > maximum)
            {
                throw new ArgumentException($"参数 {option} 必须是 {minimum}–{maximum} 范围内的数值。");
            }

            return parsed;
        }
    }
}
