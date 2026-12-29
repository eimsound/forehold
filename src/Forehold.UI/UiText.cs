using Fuju.Editor;

namespace Forehold.Desktop;

internal enum LanguageChoice { System, Chinese, English }

// The single main window publishes a translation snapshot for work outside the UI locale context.
internal static class UiText
{
    internal static UiLocale Locale { get; private set; } = new("en-US");
    internal static Messages.Snapshot Words { get; private set; } = Messages.For(Locale);
    internal static bool Chinese { get; private set; }

    internal static string LinuxLanguage(string? language, string? lcAll, string? lcMessages, string? lang)
    {
        static string? NonBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var messages = NonBlank(lcAll) ?? NonBlank(lcMessages) ?? NonBlank(lang);
        if (messages is "C" or "POSIX") return "en-US";

        // LANGUAGE takes priority, with the effective message locale as the last preference.
        var preferences = language?.Split(':', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        return PreferredLanguage(messages == null ? preferences : [.. preferences, messages]);
    }

    internal static string PreferredLanguage(string[] preferences) =>
        UiLocale.FromPreferences(preferences).MatchLanguage(["zh", "en"], "en") == "zh" ? "zh-CN" : "en-US";

    internal static string Resolve(LanguageChoice choice, string? systemLanguage)
    {
        if (choice == LanguageChoice.System && !string.IsNullOrWhiteSpace(systemLanguage))
            return PreferredLanguage([systemLanguage]);
        return choice == LanguageChoice.Chinese ? "zh-CN" : "en-US";
    }

    internal static void Start(LanguageChoice choice, string? systemLanguage)
    {
        Locale = new(Resolve(choice, systemLanguage));
        Chinese = Locale.Language == "zh-CN";
        Words = Messages.For(Locale);
        // Async diagnostic navigation has no ambient window locale.
        ControlStrings.Current = ControlStrings.For(Locale);
        EditorStrings.Current = Chinese ? new()
        {
            RoleDescription = "代码编辑器", FindAndReplace = "查找和替换", Find = "查找", Replace = "替换",
            ReplaceWith = "替换为", MatchCase = "区分大小写", WholeWord = "全字匹配", UseRegularExpression = "使用正则表达式",
            PreviousMatch = "上一个匹配项", NextMatch = "下一个匹配项", ReplaceOne = "替换", ReplaceAll = "全部替换",
            Close = "关闭", NoResults = "无匹配项", InvalidExpression = "表达式无效", MatchOf = "第 {0} 项，共 {1} 项",
            MatchCount = "{0} 个匹配项", GoToLine = "转到行", GoToLineRange = "行号，1 到 {0}",
            OriginalText = "原文", ModifiedText = "修改后", RemovedLine = "删除行", AddedLine = "新增行",
            DiffKeys = "F6 切换版本，F7 下一处更改，Shift+F7 上一处更改。"
        } : new();
    }

    // Only typed status fields are localized. Never transform free-form server text.
    internal static string EngineState(string state) => state switch
    {
        "running" or "Running" => Words.Running,
        "paused" or "Paused" => Words.Paused,
        "restarting" => Words.Restarting,
        "exited" or "Exited" => Words.Exited,
        "stopped" or "Stopped" => Words.Stopped,
        "created" or "Created" => Words.CreatedState,
        "configured" => Words.Configured,
        "removing" => Words.Removing,
        "dead" or "Dead" => Words.Dead,
        "degraded" or "Degraded" => Words.Degraded,
        "unknown" or "Unknown" => Words.Unknown,
        _ => state
    };

    internal static string EngineHealth(string health) => health switch
    {
        "healthy" => Words.Healthy,
        "unhealthy" => Words.Unhealthy,
        "starting" => Words.Starting,
        "none" => Words.None,
        _ => health
    };

    internal static string PodPhase(string phase) => phase switch
    {
        "Running" => Words.Running,
        "Succeeded" => Words.Succeeded,
        "Pending" => Words.Pending,
        "Failed" => Words.Failed,
        "Unknown" => Words.Unknown,
        _ => phase
    };
}
