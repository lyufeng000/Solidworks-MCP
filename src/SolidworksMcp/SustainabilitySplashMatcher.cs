namespace SolidworksMcp;

internal sealed record DialogChildControl(string ClassName, string Text);

internal static class SustainabilitySplashMatcher
{
    static readonly string[] AllowedTitles =
    [
        "SOLIDWORKS Sustainability",
        "SOLIDWORKS SustainabilityXpress"
    ];

    static readonly string[] DisallowedButtonTokens =
    [
        "cancel", "no", "retry", "abort", "ignore", "yes", "details", "help", "save",
        "取消", "否", "重试", "中止", "忽略", "是", "详细信息", "帮助", "保存"
    ];

    static readonly string[] DisallowedMessageKeywords =
    [
        "error", "failed", "fail", "warning", "cannot", "can't", "unable", "invalid",
        "missing", "license", "licence", "expired", "exception", "corrupt", "crash",
        "fatal", "denied", "not found", "unexpected", "problem", "unavailable",
        "错误", "失败", "警告", "无法", "无效", "缺少", "找不到", "许可", "过期",
        "异常", "损坏", "崩溃", "拒绝", "不可用", "未找到", "是否", "保存", "确认"
    ];

    static readonly string[] PositiveSplashKeywords =
    [
        "welcome", "sustainabilityxpress", "splash", "get started", "getting started",
        "don't show", "do not show", "survey", "environmental impact", "life cycle",
        "欢迎", "启动画面", "不再显示", "开始使用", "调查", "环境影响", "生命周期"
    ];

    static readonly string[] CheckBoxHints =
    [
        "don't show", "do not show", "不再显示"
    ];

    internal static bool IsSplashDialog(
        string? className,
        string? title,
        IReadOnlyList<DialogChildControl>? childControls)
    {
        if (!string.Equals(className, "#32770", StringComparison.Ordinal))
            return false;

        string trimmedTitle = (title ?? "").Trim();
        if (!AllowedTitles.Any(t => string.Equals(t, trimmedTitle, StringComparison.OrdinalIgnoreCase)))
            return false;

        var controls = childControls ?? [];
        int pushButtonCount = 0;
        bool hasPositiveSplashCue = false;
        bool hasUnexpectedNonTitleText = false;

        foreach (var ctrl in controls)
        {
            string ctrlClass = (ctrl.ClassName ?? "").Trim();
            string cleanText = NormalizeControlText(ctrl.Text);
            bool isButton = ctrlClass.Equals("Button", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(cleanText))
            {
                if (ContainsAnyKeyword(cleanText, DisallowedMessageKeywords))
                    return false;

                if (ContainsAnyKeyword(cleanText, PositiveSplashKeywords))
                    hasPositiveSplashCue = true;
                else if (!isButton && !AllowedTitles.Any(t => string.Equals(t, cleanText, StringComparison.OrdinalIgnoreCase)))
                    hasUnexpectedNonTitleText = true;
            }

            if (isButton)
            {
                string buttonToken = StripAcceleratorSuffix(cleanText);
                if (DisallowedButtonTokens.Any(tok => string.Equals(tok, buttonToken, StringComparison.OrdinalIgnoreCase)))
                    return false;

                bool isDontShowCheckbox = ContainsAnyKeyword(cleanText, CheckBoxHints);
                if (!isDontShowCheckbox)
                    pushButtonCount++;
            }
        }

        // Standard multi-button prompts (e.g. OK/Cancel, Yes/No, Retry/Abort) are never splash screens.
        if (pushButtonCount > 1)
            return false;

        // Require either explicit splash/welcome cue or a pure buttonless image splash with no arbitrary text.
        if (hasPositiveSplashCue)
            return true;

        return pushButtonCount == 0 && !hasUnexpectedNonTitleText;
    }

    static string NormalizeControlText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return raw.Replace("&", "", StringComparison.Ordinal).Trim();
    }

    static string StripAcceleratorSuffix(string text)
    {
        // Normalize e.g. "是(Y)" / "取消(C)" -> "是" / "取消"
        int paren = text.IndexOf('(');
        if (paren > 0 && text.EndsWith(')') && text.Length - paren <= 4)
            return text[..paren].Trim();
        return text;
    }

    static bool ContainsAnyKeyword(string text, string[] keywords)
    {
        foreach (var kw in keywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
