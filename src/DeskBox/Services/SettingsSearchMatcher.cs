using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskBox.Services;

internal static partial class SettingsSearchMatcher
{
    internal const int NoMatch = int.MaxValue;
    private const int SynonymPenalty = 15;

    // Bidirectional bilingual synonym groups (Native AOT safe static arrays; zero reflection).
    private static readonly string[][] SynonymGroups =
    [
        ["mica", "micaalt", "云母", "材质", "背景材质"],
        ["acrylic", "亚克力", "毛玻璃"],
        ["opacity", "transparency", "transparent", "alpha", "透明度", "透明", "不透明度"],
        ["hotkey", "shortcut", "keybind", "快捷键", "热键", "组合键"],
        ["autostart", "startup", "boot", "launch", "开机自动启动", "开机自启", "自启", "自启动"],
        ["webdav", "cloud", "sync", "云备份", "云同步", "同步"],
        ["backup", "snapshot", "备份", "快照"],
        ["restore", "reset", "还原", "恢复", "重置"],
        ["snap", "magnet", "align", "吸附", "贴靠", "对齐"],
        ["theme", "dark", "light", "appearance", "主题", "深色", "浅色", "暗色", "亮色", "夜间"],
        ["capsule", "collapse", "compact", "胶囊", "收起", "折叠"],
        ["stack", "stacks", "叠放", "堆叠"],
        ["tray", "systray", "notification", "托盘", "系统托盘"],
        ["shadow", "阴影"],
        ["corner", "radius", "rounded", "圆角", "方角"],
        ["memory", "ram", "cache", "trim", "performance", "内存", "缓存", "工作集", "性能"],
        ["display", "displays", "monitor", "screen", "dpi", "显示器", "多屏", "屏幕", "多显示器"],
        ["animation", "motion", "effect", "transition", "动画", "动效", "过渡", "过渡效果"],
        ["font", "fontsize", "textsize", "typography", "字体", "字号", "文字大小"],
        ["density", "spacing", "padding", "密度", "间距"],
        ["everything", "search", "搜索"],
        ["clipboard", "paste", "剪贴板"],
        ["weather", "forecast", "天气"],
        ["todo", "task", "tasks", "待办"],
        ["note", "notes", "markdown", "quickcapture", "随记", "便签", "笔记"],
        ["scrollbar", "scroll", "indicator", "滚动条", "指示条", "位置指示条"],
        ["language", "locale", "i18n", "语言"]
    ];

    // Only settings have header keys. Keep these aliases out of document,
    // clipboard and command-palette matching, and out of the displayed copy.
    internal static int GetSettingScore(
        string? query,
        string? headerKey,
        string title,
        string breadcrumb,
        string description)
    {
        string term = (query ?? string.Empty).Trim().TrimEnd('?', '？');
        int aliasScore = (headerKey, term) switch
        {
            ("Settings.GlobalHotkey.Title", "格子不见了" or "显示格子" or "隐藏格子" or "全局快捷键") => 1,
            ("Settings.ManagedStorage.OrphanRow.Title", "格子不见了" or "未关联的收纳文件夹") => 2,
            ("Settings.Displays.Title", "格子不见了" or "副屏" or "副屏拔了" or "隐藏的格子" or "找回格子" or "外接屏" or "仅在此屏幕显示" or "断屏" or "分辨率" or "自适应布局") => 3,
            ("Settings.WidgetLayerMode.Title", "格子层级" or "前后顺序" or "不想挡住窗口") => 1,
            ("Settings.ClickRaiseScope.Title", "点击格子时") => 1,
            ("Settings.ShowDesktopBehavior.Title", "按 Win+D 后" or "Win+D") => 1,
            ("Settings.Section.CapsuleMode", "收成小条") => 1,
            ("Settings.ManagedPath.Title", "文件去哪了" or "收纳路径" or "默认收纳路径" or "打开收纳目录") => 1,
            ("Settings.DragBehavior.Group.Title", "原文件别动" or "拖放行为" or "文件拖放行为") => 1,
            ("Settings.Opacity.Title", "背景透明" or "全透明") => 1,
            ("Settings.AutoStart.Title", "开机启动" or "开机就打开") => 1,
            ("Settings.AutoStart.Health", "自启诊断") => 1,
            ("Settings.SilentStartup.Title", "静默启动") => 1,
            ("Settings.Theme.Title", "颜色模式" or "应用主题" or "浅色模式" or "深色模式") => 1,
            ("Settings.Performance.Mode.Title", "性能与资源" or "缓存容量" or "空闲时压缩内存占用" or "空闲缓存回收") => 1,
            ("Settings.Density.Title", "显示密度" or "图标与排版间距" or "图标间距") => 1,
            ("Settings.Density.Scale.Title", "整体密度") => 1,
            ("Settings.AppearanceDetail.Title", "文件与图标显示") => 1,
            ("Settings.StorageOverview.GroupHeader", "文件与数据存放位置") => 1,
            ("Settings.DragOutTips.Group.Title", "拖动按键提示" or "拖放结果提示") => 1,
            ("Settings.Material.Title", "窗口材质与背景" or "格子材质与背景" or "背景材质") => 1,
            ("Settings.MaterialIntensity.Title", "材质浓度") => 1,
            ("Settings.Group.Animation.Title", "格子显示与隐藏动画" or "显示与隐藏动画") => 1,
            ("Settings.WidgetSnap.Spacing.Title", "格子间距") => 1,
            ("Settings.Interaction.Hover.Title", "格子操作按钮" or "格子标题栏按钮") => 1,
            ("Settings.ShellContextMenu.Title", "桌面与资源管理器右键菜单") => 1,
            ("Settings.Displays.NewWidgets.Header", "新格子的显示器") => 1,
            ("Settings.FileMenu.Title", "打开方式" or "文件右键菜单" or "文件和文件夹的打开方式") => 1,
            ("Settings.FileWidget.FolderOpenBehavior.Title", "文件夹打开方式") => 1,
            ("Settings.ContentEditor.EnterBehavior.Title", "回车键行为" or "回车" or "回车保存" or "换行" or "回车换行" or "连续输入" or "Enter" or "Enter 键操作") => 1,
            ("Settings.Todo.Recognition", "自动识别待办时间" or "时间识别" or "自然语言" or "识别时间" or "时段") => 1,
            ("Settings.Todo.ReminderEnabled.Title", "待办提醒" or "任务提醒" or "提醒时间" or "到期通知") => 1,
            ("Settings.Todo.AllDayReminder.Title", "全天任务提醒" or "全天提醒" or "只设日期") => 1,
            ("Settings.QuickCapture.WideLayout.Title", "宽屏布局" or "分栏" or "双栏" or "双列" or "单栏") => 1,
            ("Settings.Todo.DefaultFilter.Title", "默认视图" or "待办默认视图") => 1,
            ("Settings.QuickCapture.DefaultView.Title", "默认视图" or "打开随记时显示" or "固定随记") => 1,
            ("Settings.QuickCapture.MirrorFolder.Title", "镜像" or "本地镜像" or "Markdown 镜像" or "导出随记") => 1,
            ("Settings.QuickCapture.RemoteImages.Title", "网络图片" or "远程图片") => 1,
            ("Settings.AttachmentStorageMode.Title", "附件保存方式" or "复制附件" or "关联文件") => 1,
            ("Settings.ContentEditor.PreviewLines.Title", "列表内容行数" or "摘要行数" or "显示几行") => 1,
            ("Settings.Tabs.ShowBar", "分类栏" or "标签栏" or "隐藏分类" or "Tab 栏") => 1,
            ("Settings.Music.SpectrumLiveAudioCapture.Title", "实时音频频谱分析") => 1,
            ("Settings.Glance.CurrentInstance.Title", "当前编辑的时光格子") => 1,
            ("Settings.Clipboard.Enable.Title", "启用剪贴板格子") => 1,
            ("Settings.Clipboard.Recording.Title", "不想记录复制内容") => 1,
            ("Settings.Search.DesktopEntry.Handoff.Title", "桌面输入唤起方式" or "搜索窗口打开方式" or "格子内搜索" or "搜索弹窗") => 1,
            ("Settings.Search.LocalScope.Title", "搜索内容与分类标签") => 1,
            ("Settings.Search.ResultsView.Title", "结果视图与排序" or "默认排序方式" or "列表排序栏" or "结果分类筛选栏" or "默认展开详情侧栏" or "搜索结果显示与排序") => 1,
            ("Settings.DataBackup.Manual.Title", "手动备份与恢复" or "换电脑") => 1,
            ("Settings.CloudBackup.Scope.Title", "同步内容范围") => 1,
            ("Settings.Restore.Title", "重置默认设置") => 1,
            ("Settings.About.Diagnostics.Title", "故障排查与诊断") => 1,
            ("Settings.DragDropPermission.Title", "拖拽诊断") => 1,
            ("DesktopOrganization.Auto.Title", "自动分类") => 1,
            _ => NoMatch
        };

        return Math.Min(aliasScore, GetScore(query, title, breadcrumb, description));
    }

    internal static int GetScore(
        string? query,
        string title,
        string breadcrumb,
        string description)
    {
        string[] terms = (query ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return GetScore(terms.AsSpan(), title, breadcrumb, description);
    }

    internal static string FoldTurkishI(string value)
    {
        if (string.IsNullOrEmpty(value) || value.IndexOfAny('\u0130', '\u0131') < 0)
        {
            return value;
        }

        return string.Create(value.Length, value, static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                char ch = src[i];
                dst[i] = ch is '\u0130' or '\u0131' ? 'i' : ch;
            }
        });
    }

    internal static int GetScore(
        ReadOnlySpan<string> terms,
        string title,
        string breadcrumb,
        string description,
        bool includeSynonyms = true)
    {
        if (terms.Length == 0)
        {
            return NoMatch;
        }

        string foldedTitle = FoldTurkishI(title);
        string foldedBreadcrumb = FoldTurkishI(breadcrumb);
        string foldedDescription = FoldTurkishI(description);

        int totalScore = 0;
        for (int index = 0; index < terms.Length; index++)
        {
            string foldedTerm = FoldTurkishI(terms[index]);
            int termScore = GetTermScore(foldedTerm, foldedTitle, foldedBreadcrumb, foldedDescription, includeSynonyms);
            if (termScore == NoMatch)
            {
                return NoMatch;
            }

            totalScore += termScore;
        }

        return totalScore;
    }

    internal static double ConvertMatchScoreToSearchRelevance(int matcherScore)
    {
        if (matcherScore == NoMatch || matcherScore < 0)
        {
            return 0;
        }

        return matcherScore switch
        {
            0 => 100,
            <= 12 => 84,
            <= 29 => 62,
            30 => 78,
            <= 38 => 70,
            <= 55 => 52,
            <= 80 => 42,
            _ => Math.Max(28, 96 - (matcherScore * 0.45))
        };
    }

    private static int GetTermScore(
        string term,
        string title,
        string breadcrumb,
        string description,
        bool includeSynonyms)
    {
        int bestScore = GetDirectTermScore(term, title, breadcrumb, description);
        if (bestScore == 0)
        {
            return 0;
        }

        // Bilingual synonym expansion: lets English queries match localized Chinese UI and vice versa.
        for (int groupIndex = 0; includeSynonyms && groupIndex < SynonymGroups.Length; groupIndex++)
        {
            string[] group = SynonymGroups[groupIndex];
            if (!GroupMatchesTerm(group, term))
            {
                continue;
            }

            for (int candidateIndex = 0; candidateIndex < group.Length; candidateIndex++)
            {
                string candidate = group[candidateIndex];
                if (string.Equals(candidate, term, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int candidateDirect = GetDirectTermScore(candidate, title, breadcrumb, description);
                if (candidateDirect != NoMatch)
                {
                    bestScore = Math.Min(bestScore, candidateDirect + SynonymPenalty);
                }
            }
        }

        // CJK Pinyin initials & multi-reading syllable-boundary full Pinyin matching (2+ ASCII letters).
        if (term.Length >= 2 && IsAsciiLetters(term))
        {
            int titlePinyin = GetPinyinFieldScore(term, title, exactScore: 30, prefixScore: 34, substringBaseScore: 44);
            if (titlePinyin != NoMatch)
            {
                bestScore = Math.Min(bestScore, titlePinyin);
            }
            else
            {
                int breadcrumbPinyin = GetPinyinFieldScore(term, breadcrumb, exactScore: 62, prefixScore: 65, substringBaseScore: 70);
                if (breadcrumbPinyin != NoMatch)
                {
                    bestScore = Math.Min(bestScore, breadcrumbPinyin);
                }
                else
                {
                    int descriptionPinyin = GetPinyinFieldScore(term, description, exactScore: 105, prefixScore: 108, substringBaseScore: 112);
                    if (descriptionPinyin != NoMatch)
                    {
                        bestScore = Math.Min(bestScore, descriptionPinyin);
                    }
                }
            }
        }

        return bestScore;
    }

    private static int GetDirectTermScore(
        string term,
        string title,
        string breadcrumb,
        string description)
    {
        if (title.Equals(term, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (title.StartsWith(term, StringComparison.OrdinalIgnoreCase))
        {
            return 10;
        }

        int index = title.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            return 20 + Math.Min(index, 9);
        }

        index = breadcrumb.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            return 40 + Math.Min(index, 19);
        }

        index = description.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        return index >= 0
            ? 80 + Math.Min(index, 19)
            : NoMatch;
    }

    private static bool GroupMatchesTerm(string[] group, string term)
    {
        for (int index = 0; index < group.Length; index++)
        {
            string entry = group[index];
            if (entry.Equals(term, StringComparison.OrdinalIgnoreCase) ||
                (term.Length >= 3 && entry.StartsWith(term, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAsciiLetters(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            char c = value[index];
            bool isUpper = c >= 'A' && c <= 'Z';
            bool isLower = c >= 'a' && c <= 'z';
            if (!isUpper && !isLower)
            {
                return false;
            }
        }

        return true;
    }

    private static int GetPinyinFieldScore(
        string asciiQuery,
        string text,
        int exactScore,
        int prefixScore,
        int substringBaseScore)
    {
        if (string.IsNullOrEmpty(text) || !ContainsCjk(text))
        {
            return NoMatch;
        }

        PinyinToken[] rented = ArrayPool<PinyinToken>.Shared.Rent(text.Length);
        try
        {
            int tokenCount = ExtractPinyinTokensInto(text, rented, out bool hasLiteral);
            if (tokenCount == 0)
            {
                return NoMatch;
            }

            ReadOnlySpan<PinyinToken> tokenSpan = rented.AsSpan(0, tokenCount);
            ReadOnlySpan<char> querySpan = asciiQuery.AsSpan();
            int best = NoMatch;

            // 1. Multi-reading Pinyin initials (e.g., "tmd" -> "透明度", "cz"/"zz" -> "重置").
            if (tokenSpan.Length >= querySpan.Length)
            {
                if (MatchesInitialsAt(tokenSpan, 0, querySpan))
                {
                    if (tokenSpan.Length == querySpan.Length)
                    {
                        return exactScore;
                    }

                    best = Math.Min(best, prefixScore);
                }
                else
                {
                    int maxStart = tokenSpan.Length - querySpan.Length;
                    for (int startToken = 1; startToken <= maxStart; startToken++)
                    {
                        if (MatchesInitialsAt(tokenSpan, startToken, querySpan))
                        {
                            best = Math.Min(best, substringBaseScore + Math.Min(startToken, 9));
                            break;
                        }
                    }
                }
            }

            // Preserve complete Latin brand names alongside one initial per
            // Han character: WPS文字 -> wpswz, rather than just wwz or wpswenzi.
            for (int start = 0; hasLiteral && start < tokenSpan.Length; start++)
            {
                int score = start == 0 ? prefixScore : substringBaseScore + Math.Min(start, 9);
                if (start > 0 && score >= best) break;
                if (MatchesBrandAndInitials(tokenSpan[start..], querySpan, out bool complete))
                {
                    if (start == 0 && complete) return exactScore;
                    best = Math.Min(best, score);
                    break;
                }
            }

            // 2. Multi-reading syllable-boundary full Pinyin (e.g., "toumingdu", "chongzhi"/"zhongzhi", "suolvetu"/"suoluetu").
            if (MatchesFullPinyinFrom(tokenSpan, 0, querySpan, out bool consumedAllTokens))
            {
                if (consumedAllTokens)
                {
                    return exactScore;
                }

                best = Math.Min(best, prefixScore);
            }
            else if (best > substringBaseScore)
            {
                for (int startToken = 1; startToken < tokenSpan.Length; startToken++)
                {
                    int candidateScore = substringBaseScore + Math.Min(startToken, 9);
                    if (candidateScore >= best)
                    {
                        break;
                    }

                    if (MatchesFullPinyinFrom(tokenSpan, startToken, querySpan, out _))
                    {
                        best = candidateScore;
                        break;
                    }
                }
            }

            return best;
        }
        finally
        {
            ArrayPool<PinyinToken>.Shared.Return(rented, clearArray: true);
        }
    }

    private static bool MatchesInitialsAt(
        ReadOnlySpan<PinyinToken> tokens,
        int startToken,
        ReadOnlySpan<char> query)
    {
        for (int index = 0; index < query.Length; index++)
        {
            char target = (char)(query[index] | 0x20);
            if (!tokens[startToken + index].HasInitial(target))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesBrandAndInitials(
        ReadOnlySpan<PinyinToken> tokens, ReadOnlySpan<char> query, out bool complete)
    {
        complete = false;
        bool usedLiteral = false;
        for (int i = 0; i < tokens.Length; i++)
        {
            ref readonly var token = ref tokens[i];
            if (token.IsLiteral)
            {
                var literal = token[0].AsSpan();
                if (!query.StartsWith(literal, StringComparison.OrdinalIgnoreCase)) return false;
                query = query[literal.Length..];
                usedLiteral = true;
            }
            else
            {
                if (!token.HasInitial((char)(query[0] | 0x20))) return false;
                query = query[1..];
            }
            if (query.IsEmpty)
            {
                complete = i == tokens.Length - 1;
                return usedLiteral;
            }
        }
        return false;
    }

    private static bool MatchesFullPinyinFrom(
        ReadOnlySpan<PinyinToken> tokens,
        int startToken,
        ReadOnlySpan<char> query,
        out bool consumedAllTokens)
    {
        int queryLength = query.Length;
        Span<bool> reachable = queryLength <= 128
            ? stackalloc bool[queryLength + 1]
            : new bool[queryLength + 1];
        Span<bool> next = queryLength <= 128
            ? stackalloc bool[queryLength + 1]
            : new bool[queryLength + 1];

        reachable.Clear();
        reachable[0] = true;
        bool prefixMatched = false;

        for (int tokenIndex = startToken; tokenIndex < tokens.Length; tokenIndex++)
        {
            next.Clear();
            bool anyNext = false;
            PinyinToken token = tokens[tokenIndex];

            for (int offset = 0; offset < queryLength; offset++)
            {
                if (!reachable[offset])
                {
                    continue;
                }

                ReadOnlySpan<char> remaining = query.Slice(offset);
                for (int readingIndex = 0; readingIndex < token.Count; readingIndex++)
                {
                    ReadOnlySpan<char> reading = token[readingIndex].AsSpan();
                    if (reading.Length <= remaining.Length)
                    {
                        if (remaining.StartsWith(reading, StringComparison.OrdinalIgnoreCase))
                        {
                            int newOffset = offset + reading.Length;
                            next[newOffset] = true;
                            if (newOffset < queryLength)
                            {
                                anyNext = true;
                            }
                            else if (tokenIndex < tokens.Length - 1)
                            {
                                prefixMatched = true;
                            }
                        }
                    }
                    else if (reading.StartsWith(remaining, StringComparison.OrdinalIgnoreCase))
                    {
                        prefixMatched = true;
                    }
                }
            }

            if (tokenIndex == tokens.Length - 1 && next[queryLength])
            {
                consumedAllTokens = startToken == 0;
                return true;
            }

            if (!anyNext)
            {
                consumedAllTokens = false;
                return prefixMatched;
            }

            next.CopyTo(reachable);
        }

        consumedAllTokens = false;
        return prefixMatched;
    }

    private static bool ContainsCjk(string text)
    {
        for (int index = 0; index < text.Length; index++)
        {
            char ch = text[index];
            if (ch >= CjkUnifiedStart && ch <= CjkUnifiedEnd)
            {
                return true;
            }
        }

        return false;
    }

    private static int ExtractPinyinTokensInto(string text, Span<PinyinToken> destination, out bool hasLiteral)
    {
        hasLiteral = false;
        int count = 0;
        int asciiRunStart = -1;

        for (int index = 0; index < text.Length; index++)
        {
            char ch = text[index];
            if (TryGetCjkPinyinToken(ch, out PinyinToken cjkToken))
            {
                if (asciiRunStart >= 0)
                {
                    destination[count++] = new PinyinToken(SliceLowerAscii(text, asciiRunStart, index - asciiRunStart), isLiteral: true);
                    asciiRunStart = -1;
                }

                destination[count++] = cjkToken;
            }
            else if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                if (asciiRunStart < 0)
                {
                    hasLiteral = true;
                    asciiRunStart = index;
                }
            }
            else if (asciiRunStart >= 0)
            {
                destination[count++] = new PinyinToken(SliceLowerAscii(text, asciiRunStart, index - asciiRunStart), isLiteral: true);
                asciiRunStart = -1;
            }
        }

        if (asciiRunStart >= 0)
        {
            destination[count++] = new PinyinToken(SliceLowerAscii(text, asciiRunStart, text.Length - asciiRunStart), isLiteral: true);
        }

        return count;
    }

    private static string SliceLowerAscii(string text, int start, int length)
    {
        return string.Create(length, (text, start), static (dst, state) =>
        {
            ReadOnlySpan<char> src = state.text.AsSpan(state.start, dst.Length);
            for (int i = 0; i < src.Length; i++)
            {
                char c = src[i];
                dst[i] = (c >= 'A' && c <= 'Z') ? (char)(c | 0x20) : c;
            }
        });
    }

    internal static bool TryGetCjkReadings(char ch, out string[] readings)
    {
        if (!TryGetCjkPinyinToken(ch, out PinyinToken token))
        {
            readings = [];
            return false;
        }

        readings = new string[token.Count];
        for (int index = 0; index < token.Count; index++)
        {
            readings[index] = token[index];
        }

        return true;
    }

    private static bool TryGetCjkPinyinToken(char ch, out PinyinToken token)
    {
        if (ch < CjkUnifiedStart || ch > CjkUnifiedEnd)
        {
            token = default;
            return false;
        }

        int byteOffset = (ch - CjkUnifiedStart) * 2;
        ushort code = BinaryPrimitives.ReadUInt16LittleEndian(CjkPrimarySyllableMap.Slice(byteOffset, 2));
        if (code == 0)
        {
            token = default;
            return false;
        }

        var tokenBuilder = new PinyinToken(SyllablePalette[code - 1]);
        if (TryGetVToUVariant(tokenBuilder[0], out string? primaryUVariant))
        {
            tokenBuilder.AddUnique(primaryUVariant!);
        }

        int polyIndex = Array.BinarySearch(PolyphoneCodePoints, (ushort)ch);
        if (polyIndex >= 0)
        {
            string[] alternates = PolyphoneAlternates[polyIndex];
            for (int altIndex = 0; altIndex < alternates.Length; altIndex++)
            {
                string alternate = alternates[altIndex];
                tokenBuilder.AddUnique(alternate);
                if (TryGetVToUVariant(alternate, out string? altUVariant))
                {
                    tokenBuilder.AddUnique(altUVariant!);
                }
            }
        }

        token = tokenBuilder;
        return true;
    }

    private static bool TryGetVToUVariant(string syllable, out string? uVariant)
    {
        uVariant = syllable switch
        {
            "lv" => "lu",
            "lve" => "lue",
            "nv" => "nu",
            "nve" => "nue",
            _ => null
        };
        return uVariant is not null;
    }

    private struct PinyinToken
    {
        private string _r0;
        private string? _r1;
        private string? _r2;
        private string? _r3;
        private string? _r4;

        public readonly bool IsLiteral;

        public PinyinToken(string primary, bool isLiteral = false)
        {
            IsLiteral = isLiteral;
            _r0 = primary;
            _r1 = null;
            _r2 = null;
            _r3 = null;
            _r4 = null;
            Count = 1;
        }

        public byte Count { get; private set; }

        public readonly string this[int index] => index switch
        {
            0 => _r0,
            1 => _r1!,
            2 => _r2!,
            3 => _r3!,
            4 => _r4!,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public readonly bool HasInitial(char lowerAscii)
        {
            for (int index = 0; index < Count; index++)
            {
                string reading = this[index];
                if (reading.Length > 0 && (char)(reading[0] | 0x20) == lowerAscii)
                {
                    return true;
                }
            }

            return false;
        }

        public void AddUnique(string candidate)
        {
            for (int index = 0; index < Count; index++)
            {
                if (string.Equals(this[index], candidate, StringComparison.Ordinal))
                {
                    return;
                }
            }

            switch (Count)
            {
                case 1:
                    _r1 = candidate;
                    Count = 2;
                    break;
                case 2:
                    _r2 = candidate;
                    Count = 3;
                    break;
                case 3:
                    _r3 = candidate;
                    Count = 4;
                    break;
                case 4:
                    _r4 = candidate;
                    Count = 5;
                    break;
            }
        }
    }
}
