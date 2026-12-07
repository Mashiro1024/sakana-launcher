namespace Sakana.App.Services;

// This object stays with one settings entry in the Frame's back and forward stacks.
internal sealed class ClassicSettingsHistory(string? section)
{
    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();

    internal string Section { get; private set; } = Normalize(section);
    internal bool CanGoBack => _back.Count > 0;
    internal bool CanGoForward => _forward.Count > 0;
    internal string? ParentSection => Section switch
    {
        "home" => null,
        "java-runtimes" => "java-memory",
        _ => "home"
    };

    internal IReadOnlyList<string> PathLabels => Section switch
    {
        "appearance" => ["外观与行为"],
        "java-memory" => ["启动、Java 与窗口"],
        "java-runtimes" => ["启动、Java 与窗口", "Java 运行时"],
        "downloads" => ["网络与下载"],
        "proxy" => ["代理服务器"],
        "data" => ["本地数据"],
        "about" => ["关于"],
        _ => []
    };

    internal bool Open(string? section)
    {
        var next = Normalize(section);
        if (next == Section) return false;
        _back.Push(Section);
        Section = next;
        ClearForward();
        return true;
    }

    internal bool GoBack() => Move(_back, _forward);
    internal bool GoForward() => Move(_forward, _back);
    internal void ClearForward() => _forward.Clear();

    private bool Move(Stack<string> from, Stack<string> to)
    {
        if (!from.TryPop(out var next)) return false;
        to.Push(Section);
        Section = next;
        return true;
    }

    private static string Normalize(string? section) => section switch
    {
        "game-window" => "java-memory",
        "appearance" or "java-memory" or "java-runtimes" or "downloads" or "proxy" or "data" or "about" => section,
        _ => "home"
    };
}
