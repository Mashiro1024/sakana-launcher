using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sakana.App.Services;

public sealed record AppLanguageOption(
    string Id,
    string NativeName,
    string EnglishName);

/// <summary>
/// Pure-C# trim/AOT-safe 6-language UI localization catalog for Sakana Launcher, plus Follow System.
/// Supported explicit languages:
/// - zh-CN: 简体中文（中国大陆）
/// - zh-TW: 繁體中文（中國台灣）
/// - en-US: English
/// - ja-JP: 日本語
/// - ko-KR: 한국어
/// - uk-UA: Українська
/// </summary>
public static partial class AppLocalizationCatalog
{
    public const string SystemLanguageId = "system";
    public const string SimplifiedChineseId = "zh-CN";
    public const string TraditionalChineseId = "zh-TW";
    public const string EnglishId = "en-US";
    public const string JapaneseId = "ja-JP";
    public const string KoreanId = "ko-KR";
    public const string UkrainianId = "uk-UA";
    private const string SimplifiedChineseNativeName = "简体中文（中国大陆）";

    public static IReadOnlyList<AppLanguageOption> Options { get; } =
    [
        new(SystemLanguageId, "跟随系统语言", "Follow System Language"),
        new(SimplifiedChineseId, SimplifiedChineseNativeName, "Simplified Chinese (Mainland China)"),
        new(TraditionalChineseId, "繁體中文（中國台灣）", "Traditional Chinese (Taiwan, China)"),
        new(EnglishId, "English", "English"),
        new(JapaneseId, "日本語", "Japanese"),
        new(KoreanId, "한국어", "Korean"),
        new(UkrainianId, "Українська", "Ukrainian")
    ];

    public static AppLanguageOption GetOption(string? languageId)
    {
        if (string.IsNullOrWhiteSpace(languageId))
        {
            return Options[0];
        }

        return Options.FirstOrDefault(o => string.Equals(o.Id, languageId.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? Options[0];
    }

    /// <summary>
    /// Resolves a configured language ID (including "system") to one of the 6 concrete UI language IDs.
    /// </summary>
    public static string ResolveEffectiveLanguageId(string? configuredId, CultureInfo? systemCultureOverride = null)
    {
        var option = GetOption(configuredId);
        if (!string.Equals(option.Id, SystemLanguageId, StringComparison.Ordinal))
        {
            return option.Id;
        }

        var culture = systemCultureOverride ?? CultureInfo.CurrentUICulture;
        var name = culture?.Name ?? string.Empty;
        if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Contains("Hant", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("-TW", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("-HK", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("-MO", StringComparison.OrdinalIgnoreCase))
            {
                return TraditionalChineseId;
            }

            return SimplifiedChineseId;
        }

        if (name.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) return JapaneseId;
        if (name.StartsWith("ko", StringComparison.OrdinalIgnoreCase)) return KoreanId;
        if (name.StartsWith("uk", StringComparison.OrdinalIgnoreCase)) return UkrainianId;
        return EnglishId;
    }

    public static string GetDisplayLabel(AppLanguageOption option, string effectiveLanguageId, CultureInfo? systemCultureOverride = null)
    {
        if (!string.Equals(option.Id, SystemLanguageId, StringComparison.Ordinal))
        {
            return option.NativeName;
        }

        var detectedId = ResolveEffectiveLanguageId(SystemLanguageId, systemCultureOverride);
        var detectedShort = detectedId switch
        {
            SimplifiedChineseId => "简体中文",
            TraditionalChineseId => "繁體中文",
            JapaneseId => "日本語",
            KoreanId => "한국어",
            UkrainianId => "Українська",
            _ => "English"
        };

        return effectiveLanguageId switch
        {
            SimplifiedChineseId => $"跟随系统语言（{detectedShort}）",
            TraditionalChineseId => $"跟隨系統語言（{detectedShort}）",
            JapaneseId => $"システム言語に従う（{detectedShort}）",
            KoreanId => $"시스템 언어 따르기 ({detectedShort})",
            UkrainianId => $"Мова системи ({detectedShort})",
            _ => $"Follow System ({detectedShort})"
        };
    }

    public static string Translate(string? zhCnText, string? languageId)
    {
        if (string.IsNullOrEmpty(zhCnText))
        {
            return zhCnText ?? string.Empty;
        }

        var lang = ResolveEffectiveLanguageId(languageId);
        if (string.Equals(lang, SimplifiedChineseId, StringComparison.Ordinal))
        {
            return zhCnText;
        }

        var trimmed = zhCnText.Trim();
        if (trimmed.Length == 0)
        {
            return zhCnText;
        }

        var table = AppLocalizationTables.GetTable(lang);
        if (table is not null && table.TryGetValue(trimmed, out var exact))
        {
            return RestoreWhitespace(zhCnText, exact);
        }

        if (TryTranslateDynamicPattern(trimmed, lang, out var dynamicTranslated))
        {
            return RestoreWhitespace(zhCnText, dynamicTranslated);
        }

        if (TryTranslateCompositeSegments(trimmed, lang, out var compositeTranslated))
        {
            return RestoreWhitespace(zhCnText, compositeTranslated);
        }

        if (string.Equals(lang, TraditionalChineseId, StringComparison.Ordinal))
        {
            return ConvertSimplifiedToTraditionalTaiwan(zhCnText);
        }

        return zhCnText;
    }

    public static string Format(string zhCnFormat, string? languageId, params object?[] values) =>
        string.Format(CultureInfo.CurrentCulture, Translate(zhCnFormat, languageId), values);

    internal static string? ResolveSourceText(string? current, string? original, string? lastApplied)
    {
        if (string.IsNullOrWhiteSpace(current)) return null;
        if (string.Equals(current, lastApplied, StringComparison.Ordinal) ||
            string.Equals(current, original, StringComparison.Ordinal))
        {
            return original;
        }

        return current.Any(c => c is >= '\u4E00' and <= '\u9FFF') ? current : null;
    }

    private static string RestoreWhitespace(string original, string translated)
    {
        var leading = original.Length - original.TrimStart().Length;
        var trailing = original.Length - original.TrimEnd().Length;
        if (leading == 0 && trailing == 0) return translated;
        return original[..leading] + translated + original[^trailing..];
    }

    private static bool TryTranslateCompositeSegments(string text, string lang, out string result)
    {
        result = text;
        if (!text.Contains(" · ", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = text.Split(" · ");
        var changed = false;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0) continue;

            var table = AppLocalizationTables.GetTable(lang);
            if (table is not null && table.TryGetValue(part, out var exact))
            {
                parts[i] = exact;
                changed = true;
            }
            else if (TryTranslateDynamicPattern(part, lang, out var dyn))
            {
                parts[i] = dyn;
                changed = true;
            }
            else if (string.Equals(lang, TraditionalChineseId, StringComparison.Ordinal))
            {
                var tc = ConvertSimplifiedToTraditionalTaiwan(part);
                if (!string.Equals(tc, part, StringComparison.Ordinal))
                {
                    parts[i] = tc;
                    changed = true;
                }
            }
        }

        if (!changed) return false;
        result = string.Join(" · ", parts);
        return true;
    }

    private static bool TryTranslateDynamicPattern(string text, string lang, out string result)
    {
        result = text;
        Match m;

        // "已安装模组（246 启用 / 共 246 个）" or with " · 已追踪 N 个"
        m = Regex.Match(text, @"^已安装模组（(\d+) 启用 / 共 (\d+) 个(?: · 已追踪 (\d+) 个)?）$");
        if (m.Success)
        {
            var en = m.Groups[1].Value;
            var tot = m.Groups[2].Value;
            var tr = m.Groups[3].Value;
            result = (lang, tr.Length > 0) switch
            {
                (TraditionalChineseId, true) => $"已安裝模組（{en} 啟用 / 共 {tot} 個 · 已追蹤 {tr} 個）",
                (TraditionalChineseId, false) => $"已安裝模組（{en} 啟用 / 共 {tot} 個）",
                (EnglishId, true) => $"Installed Mods ({en} enabled / {tot} total · {tr} tracked)",
                (EnglishId, false) => $"Installed Mods ({en} enabled / {tot} total)",
                (JapaneseId, true) => $"インストール済み Mod（{en} 有効 / 全 {tot} 件・{tr} 件追跡中）",
                (JapaneseId, false) => $"インストール済み Mod（{en} 有効 / 全 {tot} 件）",
                (KoreanId, true) => $"설치된 모드 ({en} 활성화 / 총 {tot}개 · {tr}개 추적 중)",
                (KoreanId, false) => $"설치된 모드 ({en} 활성화 / 총 {tot}개)",
                (UkrainianId, true) => $"Встановлені моди ({en} увімк. / усього {tot} · відстежується {tr})",
                (UkrainianId, false) => $"Встановлені моди ({en} увімк. / усього {tot})",
                _ => text
            };
            return true;
        }

        // "共 N 个实例，M 个已就绪"
        m = Regex.Match(text, @"^共 (\d+) 个实例，(\d+) 个已就绪$");
        if (m.Success)
        {
            var tot = m.Groups[1].Value;
            var ready = m.Groups[2].Value;
            result = lang switch
            {
                TraditionalChineseId => $"共 {tot} 個執行個體，{ready} 個已就緒",
                EnglishId => $"{tot} instances total, {ready} ready",
                JapaneseId => $"全 {tot} インスタンス、{ready} 件準備完了",
                KoreanId => $"총 {tot}개 인스턴스, {ready}개 준비됨",
                UkrainianId => $"Усього інстансів: {tot}, готово: {ready}",
                _ => text
            };
            return true;
        }

        // "显示 A / B 个实例"
        m = Regex.Match(text, @"^显示 (\d+) / (\d+) 个实例$");
        if (m.Success)
        {
            var a = m.Groups[1].Value;
            var b = m.Groups[2].Value;
            result = lang switch
            {
                TraditionalChineseId => $"顯示 {a} / {b} 個執行個體",
                EnglishId => $"Showing {a} / {b} instances",
                JapaneseId => $"{a} / {b} 件を表示中",
                KoreanId => $"{a} / {b}개 표시 중",
                UkrainianId => $"Показано {a} / {b}",
                _ => text
            };
            return true;
        }

        // "当前代理：XXX"
        m = Regex.Match(text, @"^当前代理：(.+)$");
        if (m.Success)
        {
            var inner = Translate(m.Groups[1].Value, lang);
            result = lang switch
            {
                TraditionalChineseId => $"目前 Proxy：{inner}",
                EnglishId => $"Current Proxy: {inner}",
                JapaneseId => $"現在のプロキシ：{inner}",
                KoreanId => $"현재 프록시: {inner}",
                UkrainianId => $"Поточний проксі: {inner}",
                _ => text
            };
            return true;
        }

        // "4 个实例" / "共 4 个实例"
        m = Regex.Match(text, @"^(?:共 )?(\d+) 个实例$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 個執行個體",
                EnglishId => n == "1" ? "1 instance" : $"{n} instances",
                JapaneseId => $"{n} 件のインスタンス",
                KoreanId => $"인스턴스 {n}개",
                UkrainianId => $"Інстансів: {n}",
                _ => text
            };
            return true;
        }

        // "共 0 套皮肤" / "0 套"
        m = Regex.Match(text, @"^(?:共 )?(\d+) 套(?:皮肤)?$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"共 {n} 套外觀",
                EnglishId => n == "1" ? "1 skin" : $"{n} skins",
                JapaneseId => $"スキン {n} 件",
                KoreanId => $"스킨 {n}개",
                UkrainianId => $"Скінів: {n}",
                _ => text
            };
            return true;
        }

        // "当前：XXX · 支持系统设置 / 无 / SOCKS5 / HTTP 与加密认证"
        m = Regex.Match(text, @"^当前：(.+?) · 支持系统设置 / 无 / SOCKS5 / HTTP 与加密认证$");
        if (m.Success)
        {
            var mode = Translate(m.Groups[1].Value, lang);
            result = lang switch
            {
                TraditionalChineseId => $"目前：{mode} · 支援系統設定 / 無 / SOCKS5 / HTTP 與加密驗證",
                EnglishId => $"Current: {mode} · Supports System / Direct / SOCKS5 / HTTP with encrypted auth",
                JapaneseId => $"現在：{mode}・システム設定 / なし / SOCKS5 / HTTP と暗号化認証に対応",
                KoreanId => $"현재: {mode} · 시스템 설정 / 없음 / SOCKS5 / HTTP 및 암호화 인증 지원",
                UkrainianId => $"Поточний: {mode} · Системний / Без проксі / SOCKS5 / HTTP із шифрованою автентифікацією",
                _ => text
            };
            return true;
        }

        // "当前：XXX"
        m = Regex.Match(text, @"^当前：(.+)$");
        if (m.Success)
        {
            var inner = Translate(m.Groups[1].Value, lang);
            result = lang switch
            {
                TraditionalChineseId => $"目前：{inner}",
                EnglishId => $"Current: {inner}",
                JapaneseId => $"現在：{inner}",
                KoreanId => $"현재: {inner}",
                UkrainianId => $"Поточний: {inner}",
                _ => text
            };
            return true;
        }

        // "下载源：XXX"
        m = Regex.Match(text, @"^下载源：(.+)$");
        if (m.Success)
        {
            var inner = Translate(m.Groups[1].Value, lang);
            result = lang switch
            {
                TraditionalChineseId => $"下載來源：{inner}",
                EnglishId => $"Download Source: {inner}",
                JapaneseId => $"ダウンロード元：{inner}",
                KoreanId => $"다운로드 소스: {inner}",
                UkrainianId => $"Джерело: {inner}",
                _ => text
            };
            return true;
        }

        // "本地数据占用 3.98 GB"
        m = Regex.Match(text, @"^本地数据占用 (.+)$");
        if (m.Success)
        {
            var size = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"本機資料佔用 {size}",
                EnglishId => $"Local storage: {size}",
                JapaneseId => $"ローカル容量 {size}",
                KoreanId => $"로컬 저장 공간 {size}",
                UkrainianId => $"Локальні дані: {size}",
                _ => text
            };
            return true;
        }

        // "本机物理内存：约 31.1 GB"
        m = Regex.Match(text, @"^本机物理内存：约 (.+)$");
        if (m.Success)
        {
            var ram = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"本機實體記憶體：約 {ram}",
                EnglishId => $"System RAM: ~{ram}",
                JapaneseId => $"搭載物理メモリ：約 {ram}",
                KoreanId => $"시스템 물리 메모리: 약 {ram}",
                UkrainianId => $"Фізична ОЗП: ~{ram}",
                _ => text
            };
            return true;
        }

        // "累计游玩 X" / "游玩 X"
        m = Regex.Match(text, @"^(累计)?游玩 (.+)$");
        if (m.Success)
        {
            var isTotal = m.Groups[1].Success;
            var dur = Translate(m.Groups[2].Value, lang);
            result = (lang, isTotal) switch
            {
                (TraditionalChineseId, true) => $"累計遊玩 {dur}",
                (TraditionalChineseId, false) => $"遊玩 {dur}",
                (EnglishId, true) => $"Total playtime: {dur}",
                (EnglishId, false) => $"Played {dur}",
                (JapaneseId, true) => $"累計プレイ {dur}",
                (JapaneseId, false) => $"プレイ {dur}",
                (KoreanId, true) => $"총 플레이 {dur}",
                (KoreanId, false) => $"플레이 {dur}",
                (UkrainianId, true) => $"Загальний час: {dur}",
                (UkrainianId, false) => $"У грі: {dur}",
                _ => text
            };
            return true;
        }

        // "共启动 A 次 · B 个实例"
        m = Regex.Match(text, @"^共启动 (\d+) 次 · (\d+) 个实例$");
        if (m.Success)
        {
            var launches = m.Groups[1].Value;
            var inst = m.Groups[2].Value;
            result = lang switch
            {
                TraditionalChineseId => $"共啟動 {launches} 次 · {inst} 個執行個體",
                EnglishId => $"{launches} launches · {inst} instances",
                JapaneseId => $"起動 {launches} 回・{inst} インスタンス",
                KoreanId => $"총 {launches}회 실행 · 인스턴스 {inst}개",
                UkrainianId => $"Запусків: {launches} · Інстансів: {inst}",
                _ => text
            };
            return true;
        }

        // "启动 N 次"
        m = Regex.Match(text, @"^启动 (\d+) 次$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"啟動 {n} 次",
                EnglishId => n == "1" ? "1 launch" : $"{n} launches",
                JapaneseId => $"{n} 回起動",
                KoreanId => $"{n}회 실행",
                UkrainianId => $"Запусків: {n}",
                _ => text
            };
            return true;
        }

        // Duration units: "10 分钟", "1.5 小时", "5 分钟前", "2 小时前", "3 天前"
        m = Regex.Match(text, @"^(\d+) 分钟$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 分鐘",
                EnglishId => $"{n} min",
                JapaneseId => $"{n} 分",
                KoreanId => $"{n}분",
                UkrainianId => $"{n} хв",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^([\d.,]+) 小时$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 小時",
                EnglishId => $"{n} h",
                JapaneseId => $"{n} 時間",
                KoreanId => $"{n}시간",
                UkrainianId => $"{n} год",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^(\d+) 分钟前$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 分鐘前",
                EnglishId => $"{n}m ago",
                JapaneseId => $"{n} 分前",
                KoreanId => $"{n}분 전",
                UkrainianId => $"{n} хв тому",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^(\d+) 小时前$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 小時前",
                EnglishId => $"{n}h ago",
                JapaneseId => $"{n} 時間前",
                KoreanId => $"{n}시간 전",
                UkrainianId => $"{n} год тому",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^(\d+) 天前$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 天前",
                EnglishId => $"{n}d ago",
                JapaneseId => $"{n} 日前",
                KoreanId => $"{n}일 전",
                UkrainianId => $"{n} дн. тому",
                _ => text
            };
            return true;
        }

        // "2 原版" (loader breakdown chip)
        m = Regex.Match(text, @"^(\d+) 原版$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 原版",
                EnglishId => $"{n} Vanilla",
                JapaneseId => $"{n} バニラ",
                KoreanId => $"바닐라 {n}",
                UkrainianId => $"{n} Ваніла",
                _ => text
            };
            return true;
        }

        // "Java 8 未装"
        m = Regex.Match(text, @"^Java (\d+) 未装$");
        if (m.Success)
        {
            var ver = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"Java {ver} 未安裝",
                EnglishId => $"Java {ver} Missing",
                JapaneseId => $"Java {ver} 未導入",
                KoreanId => $"Java {ver} 미설치",
                UkrainianId => $"Java {ver} відсутня",
                _ => text
            };
            return true;
        }

        // "退出代码 -1" / "游戏退出代码 -1"
        m = Regex.Match(text, @"^(?:游戏)?退出代码 (-?\d+)$");
        if (m.Success)
        {
            var code = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"結束代碼 {code}",
                EnglishId => $"Exit code {code}",
                JapaneseId => $"終了コード {code}",
                KoreanId => $"종료 코드 {code}",
                UkrainianId => $"Код виходу {code}",
                _ => text
            };
            return true;
        }

        // "Name（当前账号在线皮肤）"
        m = Regex.Match(text, @"^(.+)（当前账号在线皮肤）$");
        if (m.Success)
        {
            var player = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{player}（目前帳號線上外觀）",
                EnglishId => $"{player} (Account Online Skin)",
                JapaneseId => $"{player}（アカウントの現在のスキン）",
                KoreanId => $"{player} (현재 계정 온라인 스킨)",
                UkrainianId => $"{player} (Поточний скін акаунта)",
                _ => text
            };
            return true;
        }

        // "Microsoft 已就绪 · 共 N 个账户"
        m = Regex.Match(text, @"^Microsoft 已就绪 · 共 (\d+) 个账户$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"Microsoft 已就緒 · 共 {n} 個帳戶",
                EnglishId => $"Microsoft Ready · {n} accounts",
                JapaneseId => $"Microsoft 準備完了・{n} アカウント",
                KoreanId => $"Microsoft 준비됨 · 계정 {n}개",
                UkrainianId => $"Microsoft готово · акаунтів: {n}",
                _ => text
            };
            return true;
        }

        // "进行中 A · 已完成 B · 失败/取消 C"
        m = Regex.Match(text, @"^进行中 (\d+) · 已完成 (\d+) · 失败/取消 (\d+)$");
        if (m.Success)
        {
            var r = m.Groups[1].Value;
            var c = m.Groups[2].Value;
            var f = m.Groups[3].Value;
            result = lang switch
            {
                TraditionalChineseId => $"進行中 {r} · 已完成 {c} · 失敗/取消 {f}",
                EnglishId => $"Running {r} · Completed {c} · Failed/Cancelled {f}",
                JapaneseId => $"進行中 {r}・完了 {c}・失敗/キャンセル {f}",
                KoreanId => $"진행 중 {r} · 완료 {c} · 실패/취소 {f}",
                UkrainianId => $"Виконується: {r} · Завершено: {c} · Помилки/скасовано: {f}",
                _ => text
            };
            return true;
        }

        // "批量更新（N）…"
        m = Regex.Match(text, @"^批量更新（(\d+)）…$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"批次更新（{n}）…",
                EnglishId => $"Batch Update ({n})…",
                JapaneseId => $"一括更新（{n}）…",
                KoreanId => $"일괄 업데이트 ({n})…",
                UkrainianId => $"Пакетне оновлення ({n})…",
                _ => text
            };
            return true;
        }

        // "A / B 线程"
        m = Regex.Match(text, @"^(\d+) / (\d+) 线程$");
        if (m.Success)
        {
            var a = m.Groups[1].Value;
            var b = m.Groups[2].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{a} / {b} 執行緒",
                EnglishId => $"{a} / {b} threads",
                JapaneseId => $"{a} / {b} スレッド",
                KoreanId => $"{a} / {b} 스레드",
                UkrainianId => $"{a} / {b} потоків",
                _ => text
            };
            return true;
        }

        // "完成于 HH:mm:ss" / "开始于 HH:mm:ss" / "启动于 HH:mm"
        m = Regex.Match(text, @"^(完成于|开始于|启动于) (.+)$");
        if (m.Success)
        {
            var kind = m.Groups[1].Value;
            var time = m.Groups[2].Value;
            result = (lang, kind) switch
            {
                (TraditionalChineseId, "完成于") => $"完成於 {time}",
                (TraditionalChineseId, "开始于") => $"開始於 {time}",
                (TraditionalChineseId, _) => $"啟動於 {time}",
                (EnglishId, "完成于") => $"Finished at {time}",
                (EnglishId, "开始于") => $"Started at {time}",
                (EnglishId, _) => $"Launched at {time}",
                (JapaneseId, "完成于") => $"{time} に完了",
                (JapaneseId, "开始于") => $"{time} に開始",
                (JapaneseId, _) => $"{time} に起動",
                (KoreanId, "完成于") => $"{time} 완료",
                (KoreanId, "开始于") => $"{time} 시작",
                (KoreanId, _) => $"{time} 실행됨",
                (UkrainianId, "完成于") => $"Завершено о {time}",
                (UkrainianId, "开始于") => $"Почато о {time}",
                (UkrainianId, _) => $"Запущено о {time}",
                _ => text
            };
            return true;
        }

        // "进程 ID N" / "已运行 HH:mm" / "预计剩余 X"
        m = Regex.Match(text, @"^进程 ID (\d+)$");
        if (m.Success)
        {
            var pid = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"處理程序 ID {pid}",
                EnglishId => $"PID {pid}",
                JapaneseId => $"プロセス ID {pid}",
                KoreanId => $"프로세스 ID {pid}",
                UkrainianId => $"PID {pid}",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^已运行 (.+)$");
        if (m.Success)
        {
            var el = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"已執行 {el}",
                EnglishId => $"Running {el}",
                JapaneseId => $"稼働 {el}",
                KoreanId => $"실행 중 {el}",
                UkrainianId => $"Працює {el}",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^预计剩余 (.+)$");
        if (m.Success)
        {
            var eta = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"預計剩餘 {eta}",
                EnglishId => $"ETA {eta}",
                JapaneseId => $"残り約 {eta}",
                KoreanId => $"예상 남은 시간 {eta}",
                UkrainianId => $"Залишилось ~{eta}",
                _ => text
            };
            return true;
        }

        // "N 个安装中" / "N 个安装失败" / "N 个待安装"
        m = Regex.Match(text, @"^(\d+) 个(安装中|安装失败|待安装)$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            var st = m.Groups[2].Value;
            result = (lang, st) switch
            {
                (TraditionalChineseId, "安装中") => $"{n} 個安裝中",
                (TraditionalChineseId, "安装失败") => $"{n} 個安裝失敗",
                (TraditionalChineseId, _) => $"{n} 個待安裝",
                (EnglishId, "安装中") => $"{n} installing",
                (EnglishId, "安装失败") => $"{n} failed",
                (EnglishId, _) => $"{n} pending",
                (JapaneseId, "安装中") => $"{n} 件インストール中",
                (JapaneseId, "安装失败") => $"{n} 件失敗",
                (JapaneseId, _) => $"{n} 件未インストール",
                (KoreanId, "安装中") => $"{n}개 설치 중",
                (KoreanId, "安装失败") => $"{n}개 실패",
                (KoreanId, _) => $"{n}개 대기 중",
                (UkrainianId, "安装中") => $"Встановлюється: {n}",
                (UkrainianId, "安装失败") => $"Помилка: {n}",
                (UkrainianId, _) => $"Очікують: {n}",
                _ => text
            };
            return true;
        }

        // "N 条日志" / "N 警告" / "N 错误" / "N/M 个文件"
        m = Regex.Match(text, @"^(\d+) 条日志$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 筆記錄",
                EnglishId => $"{n} lines",
                JapaneseId => $"{n} 行のログ",
                KoreanId => $"로그 {n}줄",
                UkrainianId => $"Рядків: {n}",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^(\d+) 警告$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 警告",
                EnglishId => $"{n} warnings",
                JapaneseId => $"警告 {n}",
                KoreanId => $"경고 {n}",
                UkrainianId => $"Попереджень: {n}",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^(\d+) 错误$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 錯誤",
                EnglishId => $"{n} errors",
                JapaneseId => $"エラー {n}",
                KoreanId => $"오류 {n}",
                UkrainianId => $"Помилок: {n}",
                _ => text
            };
            return true;
        }

        // "64 个文件" / "3,439 个文件" / "12/24 个文件"
        m = Regex.Match(text, @"^([\d,/]+) 个文件$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 個檔案",
                EnglishId => n == "1" ? "1 file" : $"{n} files",
                JapaneseId => $"{n} ファイル",
                KoreanId => $"{n}개 파일",
                UkrainianId => $"{n} файлів",
                _ => text
            };
            return true;
        }

        // "共找到 19,336 个兼容项目"
        m = Regex.Match(text, @"^共找到 ([\d,]+) 个兼容项目$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"共找到 {n} 個相容專案",
                EnglishId => $"Found {n} compatible projects",
                JapaneseId => $"互換プロジェクト {n} 件",
                KoreanId => $"호환 프로젝트 {n}개 찾음",
                UkrainianId => $"Знайдено сумісних проєктів: {n}",
                _ => text
            };
            return true;
        }

        // "第 1 / 1612 页"
        m = Regex.Match(text, @"^第 (\d+) / (\d+) 页$");
        if (m.Success)
        {
            var a = m.Groups[1].Value;
            var b = m.Groups[2].Value;
            result = lang switch
            {
                TraditionalChineseId => $"第 {a} / {b} 頁",
                EnglishId => $"Page {a} / {b}",
                JapaneseId => $"{a} / {b} ページ",
                KoreanId => $"{a} / {b} 페이지",
                UkrainianId => $"Стор. {a} / {b}",
                _ => text
            };
            return true;
        }

        // "by robotkoer · 19.7M 下载" / "19.7M 下载"
        m = Regex.Match(text, @"^([\d.,]+[KMB]?) 下载$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"{n} 下載",
                EnglishId => $"{n} downloads",
                JapaneseId => $"{n} DL",
                KoreanId => $"{n} 다운로드",
                UkrainianId => $"{n} завантажень",
                _ => text
            };
            return true;
        }

        // "共找到 6 个 Java 安装；支持设为全局默认、打开目录或卸载 Sakana 托管运行时。"
        m = Regex.Match(text, @"^共找到 (\d+) 个 Java 安装；支持设为全局默认、打开目录或卸载 Sakana 托管运行时。$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"共找到 {n} 個 Java 安裝；支援設為全域預設、開啟目錄或解除安裝 Sakana 託管執行環境。",
                EnglishId => $"Found {n} Java installations; set as global default, open folder, or uninstall Sakana-managed runtimes.",
                JapaneseId => $"{n} 件の Java を検出しました。全体既定に設定・フォルダを開く・Sakana 管理版の削除が可能です。",
                KoreanId => $"Java 설치 {n}개를 찾았습니다. 전역 기본값 설정, 폴더 열기 또는 Sakana 관리 런타임 제거가 가능합니다.",
                UkrainianId => $"Знайдено інсталяцій Java: {n}. Можна зробити глобальною, відкрити папку або видалити керовану Sakana.",
                _ => text
            };
            return true;
        }

        // "总计占用 3.90 GB · 残留临时文件 0 个（0 B） · 可清理旧日志 0 个（0 B）"
        m = Regex.Match(text, @"^总计占用 (.+?) · 残留临时文件 (\d+) 个（(.+?)） · 可清理旧日志 (\d+) 个（(.+?)）$");
        if (m.Success)
        {
            var total = m.Groups[1].Value;
            var parts = m.Groups[2].Value;
            var partSize = m.Groups[3].Value;
            var logs = m.Groups[4].Value;
            var logSize = m.Groups[5].Value;
            result = lang switch
            {
                TraditionalChineseId => $"總計佔用 {total} · 殘留暫存檔 {parts} 個（{partSize}） · 可清理舊記錄 {logs} 個（{logSize}）",
                EnglishId => $"Total {total} · Leftover temp files: {parts} ({partSize}) · Cleanable old logs: {logs} ({logSize})",
                JapaneseId => $"合計 {total}・残留一時ファイル {parts} 件（{partSize}）・削除可能ログ {logs} 件（{logSize}）",
                KoreanId => $"총 {total} · 잔여 임시 파일 {parts}개 ({partSize}) · 정리 가능한 오래된 로그 {logs}개 ({logSize})",
                UkrainianId => $"Усього {total} · Залишкові файли: {parts} ({partSize}) · Старі журнали: {logs} ({logSize})",
                _ => text
            };
            return true;
        }

        // Cleanup checkboxes with file counts & sizes
        m = Regex.Match(text, @"^清理临时下载缓存（([\d,]+) 个文件，(.+?)）$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            var sz = m.Groups[2].Value;
            result = lang switch
            {
                TraditionalChineseId => $"清理暫存下載快取（{n} 個檔案，{sz}）",
                EnglishId => $"Clean temporary download cache ({n} files, {sz})",
                JapaneseId => $"一時ダウンロードキャッシュを削除（{n} ファイル、{sz}）",
                KoreanId => $"임시 다운로드 캐시 정리 ({n}개 파일, {sz})",
                UkrainianId => $"Очистити тимчасовий кеш завантажень ({n} файлів, {sz})",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^清理中断下载残留的 \.part / \.tmp 文件（([\d,]+) 个文件，(.+?)）$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            var sz = m.Groups[2].Value;
            result = lang switch
            {
                TraditionalChineseId => $"清理中斷下載殘留的 .part / .tmp 檔案（{n} 個檔案，{sz}）",
                EnglishId => $"Clean leftover .part / .tmp files ({n} files, {sz})",
                JapaneseId => $"中断された .part / .tmp ファイルを削除（{n} ファイル、{sz}）",
                KoreanId => $"중단된 .part / .tmp 파일 정리 ({n}개 파일, {sz})",
                UkrainianId => $"Видалити залишкові .part / .tmp файли ({n} файлів, {sz})",
                _ => text
            };
            return true;
        }

        m = Regex.Match(text, @"^清理 7 天前的历史启动器日志（([\d,]+) 个文件，(.+?)）$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            var sz = m.Groups[2].Value;
            result = lang switch
            {
                TraditionalChineseId => $"清理 7 天前的歷史啟動器記錄檔（{n} 個檔案，{sz}）",
                EnglishId => $"Clean launcher logs older than 7 days ({n} files, {sz})",
                JapaneseId => $"7 日以上前のランチャーログを削除（{n} ファイル、{sz}）",
                KoreanId => $"7일 이전 런처 로그 정리 ({n}개 파일, {sz})",
                UkrainianId => $"Видалити журнали лаунчера старші за 7 днів ({n} файлів, {sz})",
                _ => text
            };
            return true;
        }

        // "共 N 张截图（点击可查看大图、重命名或设为实例图标）"
        m = Regex.Match(text, @"^共 (\d+) 张截图（点击可查看大图、重命名或设为实例图标）$");
        if (m.Success)
        {
            var n = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"共 {n} 張擷取畫面（點擊可檢視大圖、重新命名或設為執行個體圖示）",
                EnglishId => $"{n} screenshots (click to view full size, rename, or set as instance icon)",
                JapaneseId => $"スクリーンショット {n} 枚（クリックで拡大・名前変更・アイコン設定）",
                KoreanId => $"스크린샷 {n}장 (클릭하여 크게 보기, 이름 변경 또는 아이콘 설정)",
                UkrainianId => $"Знімків екрана: {n} (натисніть для перегляду, перейменування або встановлення іконки)",
                _ => text
            };
            return true;
        }

        // "自动优选 · BMCLAPI (123 ms)" / "自动优选 · 官方源 (123 ms)"
        m = Regex.Match(text, @"^自动优选 · (BMCLAPI|官方源)(?: \((\d+ ms)\))?$");
        if (m.Success)
        {
            var src = m.Groups[1].Value == "官方源" ? Translate("官方源", lang) : "BMCLAPI";
            var ms = m.Groups[2].Success ? $" ({m.Groups[2].Value})" : string.Empty;
            var autoLabel = Translate("自动优选", lang);
            result = $"{autoLabel} · {src}{ms}";
            return true;
        }

        // "缺少前置：X" / "前置已停用：X" / "可更新至 X"
        m = Regex.Match(text, @"^(缺少前置：|前置已停用：|可更新至 )(.+)$");
        if (m.Success)
        {
            var kind = m.Groups[1].Value;
            var detail = m.Groups[2].Value;
            result = (lang, kind) switch
            {
                (TraditionalChineseId, "缺少前置：") => $"缺少前置：{detail}",
                (TraditionalChineseId, "前置已停用：") => $"前置已停用：{detail}",
                (TraditionalChineseId, _) => $"可更新至 {detail}",
                (EnglishId, "缺少前置：") => $"Missing dep: {detail}",
                (EnglishId, "前置已停用：") => $"Disabled dep: {detail}",
                (EnglishId, _) => $"Update: {detail}",
                (JapaneseId, "缺少前置：") => $"前提不足：{detail}",
                (JapaneseId, "前置已停用：") => $"前提無効：{detail}",
                (JapaneseId, _) => $"{detail} へ更新可",
                (KoreanId, "缺少前置：") => $"선행 모드 부족: {detail}",
                (KoreanId, "前置已停用：") => $"선행 모드 비활성: {detail}",
                (KoreanId, _) => $"{detail} 업데이트 가능",
                (UkrainianId, "缺少前置：") => $"Бракує залежності: {detail}",
                (UkrainianId, "前置已停用：") => $"Вимкнена залежність: {detail}",
                (UkrainianId, _) => $"Оновлення: {detail}",
                _ => text
            };
            return true;
        }

        // "发现新版本 X"
        m = Regex.Match(text, @"^发现新版本 (.+)$");
        if (m.Success)
        {
            var ver = m.Groups[1].Value;
            result = lang switch
            {
                TraditionalChineseId => $"發現新版本 {ver}",
                EnglishId => $"Update Available: {ver}",
                JapaneseId => $"新しいバージョン {ver} が利用可能",
                KoreanId => $"새 버전 {ver} 사용 가능",
                UkrainianId => $"Доступне оновлення {ver}",
                _ => text
            };
            return true;
        }

        return false;
    }

    /// <summary>
    /// Converts Simplified Chinese terms and characters to authentic Traditional Chinese (Taiwan usage)
    /// so dynamic runtime messages never leak Simplified Chinese glyphs in zh-TW mode.
    /// </summary>
    public static string ConvertSimplifiedToTraditionalTaiwan(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;

        return input.Contains(SimplifiedChineseNativeName, StringComparison.Ordinal)
            ? string.Join(SimplifiedChineseNativeName, input.Split(SimplifiedChineseNativeName).Select(ConvertTaiwanSegment))
            : ConvertTaiwanSegment(input);
    }

    private static string ConvertTaiwanSegment(string input)
    {
        var s = input;
        foreach (var (sc, tc) in TaiwanTermReplacements)
        {
            if (s.Contains(sc, StringComparison.Ordinal))
            {
                s = s.Replace(sc, tc, StringComparison.Ordinal);
            }
        }

        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            sb.Append(SimplifiedToTraditionalCharMap.TryGetValue(ch, out var mapped) ? mapped : ch);
        }

        return sb.ToString();
    }

    private static readonly (string Sc, string Tc)[] TaiwanTermReplacements =
    [
        ("繁体中文（中国台湾）", "繁體中文（中國台灣）"),
        ("中国台湾", "中國台灣"),
        ("中国大陆", "中國大陸"),
        ("软件", "軟體"),
        ("硬件", "硬體"),
        ("默认", "預設"),
        ("文件夹", "資料夾"),
        ("文件", "檔案"),
        ("内存", "記憶體"),
        ("网络", "網路"),
        ("服务器", "伺服器"),
        ("设置", "設定"),
        ("缓存", "快取"),
        ("刷新", "重新整理"),
        ("批量", "批次"),
        ("并发", "並行"),
        ("线程", "執行緒"),
        ("进程", "處理程序"),
        ("加载器", "載入器"),
        ("启动器", "啟動器"),
        ("压缩包", "壓縮檔"),
        ("整合包", "模組包"),
        ("模组", "模組"),
        ("光影包", "光影包"),
        ("资源包", "資源包"),
        ("数据包", "資料包"),
        ("存档", "存檔"),
        ("崩溃", "當機"),
        ("日志", "記錄檔"),
        ("截图", "螢幕擷取畫面"),
        ("链接", "連結"),
        ("登录", "登入"),
        ("账号", "帳號"),
        ("账户", "帳戶"),
        ("密码", "密碼"),
        ("代理服务器", "Proxy 伺服器"),
        ("剪贴板", "剪貼簿"),
        ("任务栏", "工作列"),
        ("系统托盘", "系統匣"),
        ("自定义", "自訂"),
        ("快捷键", "快速鍵"),
        ("快捷方式", "捷徑"),
        ("分辨率", "解析度"),
        ("全屏", "全螢幕"),
        ("运行", "執行"),
        ("校验", "驗證"),
        ("卸载", "解除安裝"),
        ("导入", "匯入"),
        ("导出", "匯出"),
        ("备份", "備份"),
        ("克隆", "複製"),
        ("重命名", "重新命名"),
        ("环境变量", "環境變數"),
        ("正版", "正版"),
        ("离线", "離線"),
        ("信息", "資訊"),
        ("数据", "資料"),
        ("支持", "支援"),
        ("拖拽", "拖曳"),
        ("拖放", "拖放"),
        ("弹窗", "對話框"),
        ("菜单", "選單"),
        ("窗口", "視窗"),
        ("面板", "面板"),
        ("标签", "標籤"),
        ("图标", "圖示"),
        ("外观", "外觀"),
        ("主题", "佈景主題"),
        ("强调色", "輔色"),
        ("许可证", "授權條款"),
        ("开源", "開源"),
        ("追踪", "追蹤"),
        ("覆盖", "覆蓋"),
        ("覆写", "覆寫"),
        ("启用", "啟用"),
        ("停用", "停用"),
        ("安装", "安裝"),
        ("启动", "啟動"),
        ("下载", "下載"),
        ("更新", "更新"),
        ("删除", "刪除"),
        ("移除", "移除"),
        ("搜索", "搜尋"),
        ("筛选", "篩選"),
        ("排序", "排序"),
        ("确认", "確認"),
        ("取消", "取消"),
        ("关闭", "關閉"),
        ("保存", "儲存"),
        ("清空", "清除"),
        ("还原", "還原"),
        ("修复", "修復"),
        ("预览", "預覽"),
        ("概览", "概覽"),
        ("详情", "詳細資訊"),
        ("备注", "備註"),
        ("统计", "統計"),
        ("诊断", "診斷"),
        ("警告", "警告"),
        ("错误", "錯誤"),
        ("成功", "成功"),
        ("失败", "失敗"),
        ("进行中", "進行中"),
        ("已完成", "已完成"),
        ("已取消", "已取消"),
        ("待安装", "待安裝"),
        ("环境已就绪", "環境已就緒"),
        ("游玩", "遊玩"),
        ("欢迎回来", "歡迎回來"),
        ("皮肤", "外觀造型"),
        ("披风", "披風"),
        ("鞘翅", "鞘翅"),
        ("衣柜", "衣櫃"),
        ("工坊", "工坊"),
        ("鼠标", "滑鼠"),
        ("滚轮", "滾輪"),
        ("右键", "右鍵"),
        ("左键", "左鍵"),
        ("双击", "連按兩下"),
        ("点击", "點擊"),
        ("选择", "選擇"),
        ("切换", "切換"),
        ("仅", "僅")
    ];

    private static readonly Dictionary<char, char> SimplifiedToTraditionalCharMap = new()
    {
        ['简'] = '簡', ['体'] = '體', ['繁'] = '繁', ['国'] = '國', ['陆'] = '陸', ['湾'] = '灣',
        ['启'] = '啟', ['动'] = '動', ['实'] = '實', ['库'] = '庫', ['发'] = '發', ['现'] = '現',
        ['载'] = '載', ['录'] = '錄', ['账'] = '帳', ['户'] = '戶', ['设'] = '設', ['置'] = '置',
        ['观'] = '觀', ['为'] = '為', ['语'] = '語', ['言'] = '言', ['字'] = '字', ['换'] = '換',
        ['显'] = '顯', ['示'] = '示', ['隐'] = '隱', ['藏'] = '藏', ['关'] = '關', ['闭'] = '閉',
        ['开'] = '開', ['打'] = '打', ['选'] = '選', ['择'] = '擇', ['项'] = '項', ['目'] = '目',
        ['览'] = '覽', ['详'] = '詳', ['情'] = '情', ['组'] = '組', ['模'] = '模', ['内'] = '內',
        ['容'] = '容', ['资'] = '資', ['源'] = '源', ['数'] = '數', ['据'] = '據', ['世'] = '世',
        ['界'] = '界', ['务'] = '務', ['器'] = '器', ['志'] = '誌', ['崩'] = '崩', ['溃'] = '潰',
        ['备'] = '備', ['注'] = '註', ['签'] = '簽', ['标'] = '標', ['题'] = '題', ['称'] = '稱',
        ['名'] = '名', ['版'] = '版', ['本'] = '本', ['原'] = '原', ['创'] = '創', ['建'] = '建',
        ['删'] = '刪', ['除'] = '除', ['复'] = '複', ['制'] = '制', ['导'] = '導', ['入'] = '入',
        ['出'] = '出', ['检'] = '檢', ['查'] = '查', ['测'] = '測', ['试'] = '試', ['验'] = '驗',
        ['证'] = '證', ['修'] = '修', ['单'] = '單', ['人'] = '人', ['联'] = '聯', ['机'] = '機',
        ['网'] = '網', ['络'] = '絡', ['连'] = '連', ['接'] = '接', ['断'] = '斷', ['线'] = '線',
        ['速'] = '速', ['率'] = '率', ['度'] = '度', ['优'] = '優', ['化'] = '化', ['处'] = '處',
        ['理'] = '理', ['计'] = '計', ['算'] = '算', ['统'] = '統', ['总'] = '總', ['累'] = '累',
        ['时'] = '時', ['间'] = '間', ['长'] = '長', ['短'] = '短', ['高'] = '高', ['低'] = '低',
        ['宽'] = '寬', ['大'] = '大', ['小'] = '小', ['多'] = '多', ['少'] = '少', ['全'] = '全',
        ['部'] = '部', ['分'] = '分', ['类'] = '類', ['型'] = '型', ['状'] = '狀', ['态'] = '態',
        ['进'] = '進', ['行'] = '行', ['完'] = '完', ['成'] = '成', ['败'] = '敗', ['错'] = '錯',
        ['误'] = '誤', ['警'] = '警', ['告'] = '告', ['提'] = '提', ['醒'] = '醒', ['说'] = '說',
        ['明'] = '明', ['帮'] = '幫', ['助'] = '助', ['于'] = '於', ['与'] = '與', ['和'] = '和',
        ['或'] = '或', ['从'] = '從', ['至'] = '至', ['到'] = '到', ['给'] = '給', ['对'] = '對',
        ['将'] = '將', ['把'] = '把', ['被'] = '被', ['让'] = '讓', ['使'] = '使', ['用'] = '用',
        ['无'] = '無', ['没'] = '沒', ['暂'] = '暫', ['还'] = '還', ['已'] = '已', ['经'] = '經',
        ['正'] = '正', ['当'] = '當', ['前'] = '前', ['后'] = '後', ['上'] = '上', ['下'] = '下',
        ['左'] = '左', ['右'] = '右', ['中'] = '中', ['里'] = '裡', ['边'] = '邊', ['页'] = '頁',
        ['面'] = '面', ['头'] = '頭', ['尾'] = '尾', ['点'] = '點', ['击'] = '擊', ['按'] = '按',
        ['键'] = '鍵', ['盘'] = '盤', ['储'] = '儲', ['存'] = '存', ['保'] = '保', ['留'] = '留',
        ['清'] = '清', ['空'] = '空', ['重'] = '重', ['新'] = '新', ['旧'] = '舊', ['来'] = '來',
        ['去'] = '去', ['回'] = '回', ['退'] = '退', ['停'] = '停', ['止'] = '止', ['继'] = '繼',
        ['续'] = '續', ['等'] = '等', ['待'] = '待', ['准'] = '準', ['就'] = '就', ['绪'] = '緒',
        ['环'] = '環', ['境'] = '境', ['变'] = '變', ['量'] = '量', ['参'] = '參', ['径'] = '徑',
        ['夹'] = '夾', ['档'] = '檔', ['压'] = '壓', ['缩'] = '縮', ['解'] = '解', ['包'] = '包',
        ['图'] = '圖', ['片'] = '片', ['截'] = '截', ['画'] = '畫', ['风'] = '風', ['肤'] = '膚',
        ['柜'] = '櫃', ['条'] = '條', ['细'] = '細', ['苗'] = '苗', ['典'] = '典', ['层'] = '層',
        ['背'] = '背', ['装'] = '裝', ['饰'] = '飾', ['护'] = '護', ['安'] = '安', ['密'] = '密',
        ['码'] = '碼', ['钥'] = '鑰', ['凭'] = '憑', ['认'] = '認', ['权'] = '權', ['限'] = '限',
        ['许'] = '許', ['可'] = '可', ['协'] = '協', ['议'] = '議', ['商'] = '商', ['义'] = '義',
        ['衬'] = '襯', ['黑'] = '黑', ['宋'] = '宋', ['雅'] = '雅', ['微'] = '微', ['软'] = '軟',
        ['视'] = '視', ['窗'] = '窗', ['浅'] = '淺', ['深'] = '深', ['色'] = '色', ['调'] = '調',
        ['跟'] = '跟', ['随'] = '隨', ['执'] = '執', ['运'] = '運', ['营'] = '營', ['稳'] = '穩',
        ['定'] = '定', ['轻'] = '輕', ['独'] = '獨', ['立'] = '立', ['配'] = '配', ['专'] = '專',
        ['属'] = '屬', ['级'] = '級', ['别'] = '別', ['仅'] = '僅', ['满'] = '滿', ['足'] = '足',
        ['缺'] = '缺', ['冲'] = '衝', ['突'] = '突', ['补'] = '補', ['批'] = '批', ['追'] = '追',
        ['踪'] = '蹤', ['识'] = '識', ['绑'] = '綁', ['反'] = '反', ['馈'] = '饋', ['问'] = '問',
        ['仓'] = '倉', ['镜'] = '鏡', ['像'] = '像', ['官'] = '官', ['方'] = '方', ['际'] = '際',
        ['区'] = '區', ['域'] = '域', ['地'] = '地', ['址'] = '址', ['端'] = '端', ['口'] = '口',
        ['通'] = '通', ['过'] = '過', ['直'] = '直', ['达'] = '達', ['畅'] = '暢', ['滞'] = '滯',
        ['延'] = '延', ['迟'] = '遲', ['临'] = '臨', ['残'] = '殘', ['废'] = '廢', ['占'] = '佔',
        ['磁'] = '磁', ['迁'] = '遷', ['移'] = '移', ['更'] = '更', ['改'] = '改', ['贴'] = '貼',
        ['滚'] = '滾', ['轮'] = '輪', ['放'] = '放', ['旋'] = '旋', ['转'] = '轉', ['拖'] = '拖',
        ['拽'] = '拽', ['游'] = '遊', ['玩'] = '玩', ['家'] = '家', ['冒'] = '冒', ['险'] = '險',
        ['探'] = '探', ['索'] = '索', ['尽'] = '盡', ['块'] = '塊', ['欢'] = '歡', ['迎'] = '迎',
        ['谢'] = '謝', ['请'] = '請', ['确'] = '確', ['须'] = '須', ['需'] = '需', ['应'] = '應',
        ['该'] = '該', ['会'] = '會', ['能'] = '能', ['够'] = '夠', ['效'] = '效', ['果'] = '果',
        ['质'] = '質', ['艺'] = '藝', ['术'] = '術', ['个'] = '個', ['这'] = '這', ['那'] = '那',
        ['哪'] = '哪', ['么'] = '麼', ['们'] = '們', ['您'] = '您', ['它'] = '它', ['其'] = '其',
        ['每'] = '每', ['两'] = '兩', ['几'] = '幾', ['双'] = '雙', ['万'] = '萬', ['亿'] = '億',
        ['号'] = '號', ['节'] = '節', ['划'] = '劃', ['规'] = '規', ['则'] = '則', ['链'] = '鏈',
        ['性'] = '性', ['赞'] = '讚', ['评'] = '評', ['论'] = '論', ['译'] = '譯', ['写'] = '寫',
        ['读'] = '讀', ['听'] = '聽', ['讲'] = '講', ['记'] = '記', ['忆'] = '憶', ['编'] = '編',
        ['辑'] = '輯', ['排'] = '排', ['筛'] = '篩', ['滤'] = '濾', ['搜'] = '搜', ['寻'] = '尋',
        ['找'] = '找', ['获'] = '獲', ['取'] = '取', ['得'] = '得', ['买'] = '買', ['卖'] = '賣',
        ['费'] = '費', ['免'] = '免', ['赠'] = '贈', ['送'] = '送', ['布'] = '布', ['传'] = '傳',
        ['输'] = '輸', ['递'] = '遞', ['替'] = '替', ['代'] = '代', ['升'] = '升', ['降'] = '降',
        ['增'] = '增', ['加'] = '加', ['减'] = '減', ['添'] = '添', ['插'] = '插', ['嵌'] = '嵌',
        ['套'] = '套', ['齐'] = '齊', ['匀'] = '勻', ['衡'] = '衡', ['耐'] = '耐', ['晰'] = '晰',
        ['锐'] = '銳', ['利'] = '利', ['落'] = '落', ['洁'] = '潔', ['紧'] = '緊', ['凑'] = '湊',
        ['松'] = '鬆', ['远'] = '遠', ['古'] = '古', ['历'] = '歷', ['史'] = '史', ['纪'] = '紀',
        ['书'] = '書', ['栏'] = '欄', ['框'] = '框', ['格'] = '格', ['表'] = '表', ['卡'] = '卡',
        ['织'] = '織', ['队'] = '隊', ['列'] = '列', ['堆'] = '堆', ['栈'] = '棧', ['树'] = '樹',
        ['枝'] = '枝', ['叶'] = '葉', ['根'] = '根', ['流'] = '流', ['池'] = '池', ['缓'] = '緩',
        ['锁'] = '鎖', ['私'] = '私', ['绝'] = '絕', ['严'] = '嚴', ['范'] = '範', ['兼'] = '兼',
        ['适'] = '適', ['支'] = '支', ['撑'] = '撐', ['持'] = '持', ['终'] = '終', ['台'] = '台',
        ['控'] = '控', ['异'] = '異', ['常'] = '常', ['报'] = '報', ['诊'] = '診', ['决'] = '決',
        ['办'] = '辦', ['法'] = '法', ['尝'] = '嘗', ['跳'] = '跳', ['忽'] = '忽', ['略'] = '略',
        ['强'] = '強', ['离'] = '離', ['返'] = '返', ['翻'] = '翻', ['访'] = '訪', ['浏'] = '瀏',
        ['看'] = '看', ['赏'] = '賞', ['享'] = '享', ['受'] = '受'
    };
}
