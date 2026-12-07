using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Sakana.Application;

namespace Sakana.App.Services;

public enum MinecraftLogLevel
{
    Debug,
    Info,
    Warn,
    Error
}

public sealed record FormattedLogLine(
    DateTimeOffset Timestamp,
    MinecraftLogLevel Level,
    string ThreadName,
    string LoggerName,
    string Message,
    string FormattedText,
    string RawText,
    bool IsStandardError);

public sealed record LogCrashDiagnosis(
    string Title,
    string Summary,
    string SuggestedAction,
    string? EvidenceLine);

public static partial class MinecraftLogFormatter
{
    private static readonly Regex Log4jEventStartPattern = new(
        @"<log4j:Event\b([^>]*)>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex XmlAttributePattern = new(
        @"(?<name>\w+)\s*=\s*""(?<value>[^""]*)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Log4jMessagePattern = new(
        @"<log4j:Message>\s*(?:<!\[CDATA\[(?<cdata>.*?)\]\]>|(?<plain>.*?))\s*</log4j:Message>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex Log4jThrowablePattern = new(
        @"<log4j:Throwable>\s*(?:<!\[CDATA\[(?<cdata>.*?)\]\]>|(?<plain>.*?))\s*</log4j:Throwable>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex StandardLogLinePattern = new(
        @"^\[(?<time>\d{2}:\d{2}:\d{2}(?:\.\d+)?)\]\s*\[(?<thread>[^/\]]+)/(?<level>TRACE|DEBUG|INFO|WARN|WARNING|ERROR|FATAL)\](?:\s*\((?<logger>[^)]+)\))?:?\s*(?<message>.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex UnsupportedClassVersionPattern = new(
        @"class file version\s+(?<major>\d+)\.\d+|UnsupportedClassVersionError",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ClassFileMajorVersionPattern = new(
        @"class file version\s+(?<major>\d+)\.\d+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex JavaHeapExhaustedPattern = new(
        @"Java heap space|GC overhead limit exceeded",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NativeMemoryExhaustedPattern = new(
        @"native memory allocation.*failed|insufficient memory for the Java Runtime Environment|could not reserve enough space for .*object heap|paging file is too small",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex OutOfMemoryPattern = new(
        @"\bOutOfMemoryError\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ModDependencyPattern = new(
        @"ModResolutionException|Incompatible mod set|Missing or unsupported mandatory dependencies|Mod (?<mod>[\w\-]+) requires|MissingModsException|Unsatisfied dependency",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MixinFailurePattern = new(
        @"MixinApplyError|MixinTransformerError|InvalidMixinException|Critical injection failure",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex GraphicsDriverPattern = new(
        @"GLFW error|Pixel format not accelerated|WGL:|EXCEPTION_ACCESS_VIOLATION.*(?:ig\d|atio|nvoglv|opengl)|Failed to create window",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex InvalidSessionPattern = new(
        @"Invalid session|Failed to verify username|401 Unauthorized|Authentication servers are down",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string FormatStatus(
        string instanceName,
        int lineCount,
        int warningCount,
        int errorCount,
        bool isRunning,
        int? lastExitCode,
        string? languageId)
    {
        var parts = new List<string>
        {
            instanceName,
            AppLocalizationCatalog.Format("日志 {0:N0} 条", languageId, lineCount)
        };

        if (warningCount > 0)
        {
            parts.Add(AppLocalizationCatalog.Format("警告 {0:N0} 条", languageId, warningCount));
        }

        if (errorCount > 0)
        {
            parts.Add(AppLocalizationCatalog.Format("错误 {0:N0} 条", languageId, errorCount));
        }

        if (isRunning)
        {
            parts.Add(AppLocalizationCatalog.Translate("正在运行", languageId));
        }
        else if (lastExitCode is int exitCode)
        {
            parts.Add(exitCode == 0
                ? AppLocalizationCatalog.Translate("上次正常退出", languageId)
                : AppLocalizationCatalog.Format("上次退出代码 {0}", languageId, exitCode));
        }

        return string.Join(" · ", parts);
    }

    public static IReadOnlyList<FormattedLogLine> FormatEntries(
        IReadOnlyList<MinecraftGameProcessOutput> entries,
        string instanceName,
        bool rawMode = false)
    {
        if (entries.Count == 0)
        {
            return Array.Empty<FormattedLogLine>();
        }

        if (rawMode)
        {
            var rawResult = new List<FormattedLogLine>(entries.Count);
            foreach (var entry in entries)
            {
                var isErr = entry.Output.Stream == MinecraftOutputStream.StandardError;
                var streamTag = isErr ? "ERR" : "OUT";
                var text = Truncate(entry.Output.Text);
                var level = DetectLevelFromPlainText(text, isErr);
                rawResult.Add(new FormattedLogLine(
                    entry.Output.Timestamp,
                    level,
                    streamTag,
                    string.Empty,
                    text,
                    $"{entry.Output.Timestamp.ToLocalTime():HH:mm:ss} [{streamTag}] {text}",
                    text,
                    isErr));
            }

            return rawResult;
        }

        var result = new List<FormattedLogLine>(entries.Count);
        var xmlBuffer = new StringBuilder();
        var rawLinesBuffer = new StringBuilder();
        DateTimeOffset xmlStartTimestamp = default;
        var xmlIsError = false;
        var inXmlEvent = false;

        void FlushXmlEvent()
        {
            if (!inXmlEvent)
            {
                return;
            }

            var combinedXml = xmlBuffer.ToString();
            var rawText = rawLinesBuffer.ToString();
            xmlBuffer.Clear();
            rawLinesBuffer.Clear();
            inXmlEvent = false;

            var parsed = ParseLog4jEvent(combinedXml, rawText, xmlStartTimestamp, xmlIsError);
            if (parsed is not null)
            {
                result.Add(parsed);
            }
            else if (!string.IsNullOrWhiteSpace(rawText))
            {
                result.Add(FormatPlainEntry(xmlStartTimestamp, xmlIsError, rawText));
            }
        }

        foreach (var entry in entries)
        {
            var line = entry.Output.Text ?? string.Empty;
            var isErr = entry.Output.Stream == MinecraftOutputStream.StandardError;
            var trimmed = line.Trim();

            if (!inXmlEvent && trimmed.StartsWith("<log4j:Event", StringComparison.Ordinal))
            {
                inXmlEvent = true;
                xmlStartTimestamp = entry.Output.Timestamp;
                xmlIsError = isErr;
                xmlBuffer.AppendLine(line);
                rawLinesBuffer.Append(line);
                if (trimmed.Contains("</log4j:Event>", StringComparison.Ordinal))
                {
                    FlushXmlEvent();
                }

                continue;
            }

            if (inXmlEvent)
            {
                xmlBuffer.AppendLine(line);
                rawLinesBuffer.AppendLine().Append(line);
                if (trimmed.Contains("</log4j:Event>", StringComparison.Ordinal))
                {
                    FlushXmlEvent();
                }
                else if (xmlBuffer.Length > 32768)
                {
                    // Guard against malformed/unterminated XML event blocks.
                    FlushXmlEvent();
                }

                continue;
            }

            // Skip stray empty closing tags if a rolling buffer cut an event in half.
            if (trimmed is "</log4j:Event>" or "</log4j:Message>" or "</log4j:Throwable>")
            {
                continue;
            }

            result.Add(FormatPlainEntry(entry.Output.Timestamp, isErr, line));
        }

        if (inXmlEvent)
        {
            FlushXmlEvent();
        }

        return result;
    }

    public static LogCrashDiagnosis? Diagnose(
        IReadOnlyList<FormattedLogLine> lines,
        int? lastExitCode = null,
        string languageId = AppLocalizationCatalog.SimplifiedChineseId)
    {
        LogCrashDiagnosis CreateDiagnosis(string title, string summary, string action, string? evidence) =>
            new(AppLocalizationCatalog.Translate(title, languageId), AppLocalizationCatalog.Translate(summary, languageId),
                AppLocalizationCatalog.Translate(action, languageId), evidence);

        if (lines.Count == 0 && (lastExitCode is null || lastExitCode == 0))
        {
            return null;
        }

        // Inspect errors/warnings first (from most recent backwards) so root causes surface accurately.
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            var text = line.Message;
            if (string.IsNullOrWhiteSpace(text)) continue;

            var classMatch = UnsupportedClassVersionPattern.Match(text);
            if (classMatch.Success)
            {
                var majorMatch = ClassFileMajorVersionPattern.Match(text);
                var summary = majorMatch.Success && int.TryParse(majorMatch.Groups["major"].Value, out var classMajor) && classMajor >= 52
                    ? AppLocalizationCatalog.Format("游戏或模组需要 Java {0} 或更高版本。", languageId, classMajor - 44)
                    : "游戏或模组需要比当前所选版本更新的 Java。";

                return CreateDiagnosis(
                    "检测到 Java 版本不兼容",
                    summary,
                    "请前往「实例设置 > 启动设置」切换为自动匹配 Java，或在「设置 > Java 运行时」下载对应主版本。",
                    Truncate(text, 220));
            }

            if (NativeMemoryExhaustedPattern.IsMatch(text))
            {
                return CreateDiagnosis(
                    "Java 无法获得系统内存",
                    "Java 无法从系统保留或分配所需的内存，不代表游戏的 Java 堆太小。",
                    "先关闭其他程序或正在运行的实例；如果已手动设置很高的 Java 堆上限，可降低上限后重试。",
                    Truncate(text, 220));
            }

            if (JavaHeapExhaustedPattern.IsMatch(text))
            {
                return CreateDiagnosis(
                    "检测到内存不足（OutOfMemoryError）",
                    "Minecraft 进程耗尽了分配的 Java 堆内存。",
                    "查看实例的内存分配建议；若系统仍有余量，再适度调高 Java 堆上限。",
                    Truncate(text, 220));
            }

            if (OutOfMemoryPattern.IsMatch(text))
            {
                return CreateDiagnosis(
                    "检测到内存不足（OutOfMemoryError）",
                    "Java 报告内存不足，但没有确认是 Java 堆的上限导致的。",
                    "先查看日志里的内存错误类型；不要仅凭这条提示调大 Java 堆。",
                    Truncate(text, 220));
            }

            if (ModDependencyPattern.IsMatch(text))
            {
                return CreateDiagnosis(
                    "检测到模组依赖缺失或版本冲突",
                    "当前加载器报告缺少前置模组，或已安装的模组与当前 Minecraft 版本不兼容。",
                    "请查看下方红色日志中列出的模组名称，在「管理模组」中补装对应前置或禁用冲突模组。",
                    Truncate(text, 220));
            }

            if (MixinFailurePattern.IsMatch(text))
            {
                return CreateDiagnosis(
                    "检测到 Mixin 注入崩溃",
                    "某个模组在修改游戏核心类时发生冲突（常见于渲染优化模组或跨版本模组混用）。",
                    "请检查崩溃栈中提及的模组包名，尝试逐个禁用最近新增的模组或更新至匹配的加载器版本。",
                    Truncate(text, 220));
            }

            if (GraphicsDriverPattern.IsMatch(text))
            {
                return CreateDiagnosis(
                    "检测到显卡驱动 / OpenGL 窗口创建异常",
                    "GLFW 或显卡驱动未能成功初始化 OpenGL 渲染上下文。",
                    "请更新核显/独显驱动；如果是双显卡笔记本，请在 Windows 图形设置中为 java.exe 指定高性能显卡。",
                    Truncate(text, 220));
            }

            if (InvalidSessionPattern.IsMatch(text))
            {
                return CreateDiagnosis(
                    "检测到账户会话验证失败",
                    "Minecraft 认证会话已过期或验证服务器拒绝了当前令牌。",
                    "请前往「账户」页刷新或重新登录你的 Microsoft 账户后再重启游戏。",
                    Truncate(text, 220));
            }
        }

        if (lastExitCode is int exitCode && exitCode != 0)
        {
            var lastError = lines.LastOrDefault(line => line.Level == MinecraftLogLevel.Error || line.IsStandardError);
            return CreateDiagnosis(
                AppLocalizationCatalog.Format("游戏异常退出（退出代码 {0}）", languageId, exitCode),
                "Minecraft 进程非正常终止，未匹配到常见已知模式。",
                "请开启「仅错误」筛选并查看末尾报错堆栈，或点击「打开日志文件夹」查看 crash-reports 目录。",
                lastError is not null ? Truncate(lastError.Message, 220) : null);
        }

        return null;
    }

    private static FormattedLogLine? ParseLog4jEvent(
        string xml,
        string rawText,
        DateTimeOffset fallbackTimestamp,
        bool isError)
    {
        var startMatch = Log4jEventStartPattern.Match(xml);
        if (!startMatch.Success)
        {
            return null;
        }

        var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match attr in XmlAttributePattern.Matches(startMatch.Groups[1].Value))
        {
            attrs[attr.Groups["name"].Value] = WebUtility.HtmlDecode(attr.Groups["value"].Value);
        }

        var timestamp = fallbackTimestamp;
        if (attrs.TryGetValue("timestamp", out var tsValue) && long.TryParse(tsValue, out var unixMs) && unixMs > 0)
        {
            try
            {
                timestamp = DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
            }
            catch (ArgumentOutOfRangeException)
            {
                timestamp = fallbackTimestamp;
            }
        }

        var levelString = attrs.GetValueOrDefault("level", isError ? "ERROR" : "INFO").ToUpperInvariant();
        var level = ParseLevel(levelString, isError);
        var threadName = attrs.GetValueOrDefault("thread", "main");
        var loggerFull = attrs.GetValueOrDefault("logger", string.Empty);
        var shortLogger = ShortenLoggerName(loggerFull);

        var message = ExtractTagContent(Log4jMessagePattern, xml);
        var throwable = ExtractTagContent(Log4jThrowablePattern, xml);
        var combinedMessage = string.IsNullOrWhiteSpace(throwable)
            ? message
            : string.IsNullOrWhiteSpace(message)
                ? throwable
                : $"{message}{Environment.NewLine}{throwable}";

        combinedMessage = Truncate(combinedMessage.TrimEnd());
        var levelLabel = LevelToTag(level);
        var loggerPart = string.IsNullOrEmpty(shortLogger) ? string.Empty : $" ({shortLogger})";
        var formatted = $"[{timestamp.ToLocalTime():HH:mm:ss}] [{threadName}/{levelLabel}]{loggerPart}: {combinedMessage}";

        return new FormattedLogLine(
            timestamp,
            level,
            threadName,
            shortLogger,
            combinedMessage,
            formatted,
            rawText,
            isError || level == MinecraftLogLevel.Error);
    }

    private static FormattedLogLine FormatPlainEntry(DateTimeOffset timestamp, bool isError, string text)
    {
        var safeText = Truncate(text);
        var match = StandardLogLinePattern.Match(safeText);
        if (match.Success)
        {
            var thread = match.Groups["thread"].Value;
            var levelText = match.Groups["level"].Value;
            var logger = match.Groups["logger"].Value;
            var message = match.Groups["message"].Value;
            var level = ParseLevel(levelText, isError);
            var loggerPart = string.IsNullOrEmpty(logger) ? string.Empty : $" ({logger})";
            var formatted = $"[{match.Groups["time"].Value}] [{thread}/{LevelToTag(level)}]{loggerPart}: {message}";
            return new FormattedLogLine(
                timestamp,
                level,
                thread,
                logger,
                message,
                formatted,
                safeText,
                isError || level == MinecraftLogLevel.Error);
        }

        var detectedLevel = DetectLevelFromPlainText(safeText, isError);
        var tag = isError ? "ERR" : LevelToTag(detectedLevel);
        var formattedPlain = $"[{timestamp.ToLocalTime():HH:mm:ss}] [{tag}] {safeText}";
        return new FormattedLogLine(
            timestamp,
            detectedLevel,
            tag,
            string.Empty,
            safeText,
            formattedPlain,
            safeText,
            isError);
    }

    private static string ExtractTagContent(Regex pattern, string xml)
    {
        var match = pattern.Match(xml);
        if (!match.Success)
        {
            return string.Empty;
        }

        if (match.Groups["cdata"].Success)
        {
            return match.Groups["cdata"].Value;
        }

        return WebUtility.HtmlDecode(match.Groups["plain"].Value);
    }

    private static string ShortenLoggerName(string loggerFull)
    {
        if (string.IsNullOrWhiteSpace(loggerFull))
        {
            return string.Empty;
        }

        var lastDot = loggerFull.LastIndexOf('.');
        return lastDot >= 0 && lastDot < loggerFull.Length - 1
            ? loggerFull[(lastDot + 1)..]
            : loggerFull;
    }

    private static MinecraftLogLevel ParseLevel(string? levelText, bool isError)
    {
        if (string.IsNullOrWhiteSpace(levelText))
        {
            return isError ? MinecraftLogLevel.Error : MinecraftLogLevel.Info;
        }

        return levelText.Trim().ToUpperInvariant() switch
        {
            "ERROR" or "FATAL" or "SEVERE" => MinecraftLogLevel.Error,
            "WARN" or "WARNING" => MinecraftLogLevel.Warn,
            "DEBUG" or "TRACE" => MinecraftLogLevel.Debug,
            _ => isError ? MinecraftLogLevel.Error : MinecraftLogLevel.Info
        };
    }

    private static MinecraftLogLevel DetectLevelFromPlainText(string text, bool isError)
    {
        if (isError) return MinecraftLogLevel.Error;
        if (text.Contains("/ERROR]", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("/FATAL]", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Exception", StringComparison.Ordinal) ||
            text.Contains("Caused by:", StringComparison.Ordinal))
        {
            return MinecraftLogLevel.Error;
        }

        if (text.Contains("/WARN]", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("WARNING", StringComparison.Ordinal))
        {
            return MinecraftLogLevel.Warn;
        }

        if (text.Contains("/DEBUG]", StringComparison.OrdinalIgnoreCase))
        {
            return MinecraftLogLevel.Debug;
        }

        return MinecraftLogLevel.Info;
    }

    private static string LevelToTag(MinecraftLogLevel level) => level switch
    {
        MinecraftLogLevel.Error => "ERROR",
        MinecraftLogLevel.Warn => "WARN",
        MinecraftLogLevel.Debug => "DEBUG",
        _ => "INFO"
    };

    private static string Truncate(string text, int maxLength = 4000) =>
        text.Length > maxLength ? $"{text[..maxLength]} …[行内容过长已截断]" : text;
}
