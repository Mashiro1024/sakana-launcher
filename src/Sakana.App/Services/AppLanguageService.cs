using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Sakana.App.Services;

/// <summary>
/// Live, restart-free WinUI 3 UI localization applier supporting Follow System + all 6 Sakana languages.
/// Stores original zh-CN keys on native WinUI Attached DependencyProperties (inside the C++ XAML property store)
/// so keys survive CsWinRT managed-wrapper garbage collection across unlimited consecutive language switches.
/// Walks BOTH the Logical Tree (reaching Collapsed subpanels, ScrollViewers, Flyouts, and ComboBox items)
/// and the Visual Tree (reaching realized DataTemplate containers).
/// </summary>
public static class AppLanguageService
{
    private static readonly DependencyProperty OriginalPrimaryProperty =
        DependencyProperty.RegisterAttached("OriginalPrimary", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty OriginalHeaderProperty =
        DependencyProperty.RegisterAttached("OriginalHeader", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty OriginalPlaceholderProperty =
        DependencyProperty.RegisterAttached("OriginalPlaceholder", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty OriginalSecondaryProperty =
        DependencyProperty.RegisterAttached("OriginalSecondary", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty OriginalTertiaryProperty =
        DependencyProperty.RegisterAttached("OriginalTertiary", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty OriginalToolTipProperty =
        DependencyProperty.RegisterAttached("OriginalToolTip", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty LastAppliedPrimaryProperty =
        DependencyProperty.RegisterAttached("LastAppliedPrimary", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty LastAppliedHeaderProperty =
        DependencyProperty.RegisterAttached("LastAppliedHeader", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty LastAppliedPlaceholderProperty =
        DependencyProperty.RegisterAttached("LastAppliedPlaceholder", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty LastAppliedSecondaryProperty =
        DependencyProperty.RegisterAttached("LastAppliedSecondary", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty LastAppliedTertiaryProperty =
        DependencyProperty.RegisterAttached("LastAppliedTertiary", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty LastAppliedToolTipProperty =
        DependencyProperty.RegisterAttached("LastAppliedToolTip", typeof(string), typeof(AppLanguageService), new PropertyMetadata(null));

    private static readonly DependencyProperty InfoBarTextHookedProperty =
        DependencyProperty.RegisterAttached("InfoBarTextHooked", typeof(bool), typeof(AppLanguageService), new PropertyMetadata(false));

    private static readonly ConditionalWeakTable<ItemsRepeater, object> HookedRepeaters = new();
    private static readonly ConditionalWeakTable<ListViewBase, object> HookedLists = new();

    /// <summary>The user's configured preference ("system", "zh-CN", "zh-TW", "en-US", "ja-JP", "ko-KR", or "uk-UA").</summary>
    public static string ConfiguredLanguageId { get; private set; } = AppLocalizationCatalog.SystemLanguageId;

    /// <summary>The resolved active UI language ID (one of the 6 concrete language IDs).</summary>
    public static string CurrentLanguageId { get; private set; } =
        AppLocalizationCatalog.ResolveEffectiveLanguageId(AppLocalizationCatalog.SystemLanguageId);

    /// <summary>True while <see cref="ApplyToElementTree"/> is refreshing ComboBox selections to avoid spurious saves.</summary>
    public static bool IsApplyingLanguage { get; private set; }

    public static IReadOnlyList<AppLanguageOption> Options => AppLocalizationCatalog.Options;

    public static AppLanguageOption GetOption(string? languageId) => AppLocalizationCatalog.GetOption(languageId);

    public static string GetDisplayLabel(AppLanguageOption option) =>
        AppLocalizationCatalog.GetDisplayLabel(option, CurrentLanguageId);

    public static void SetCurrentLanguage(string? configuredLanguageId)
    {
        ConfiguredLanguageId = AppLocalizationCatalog.GetOption(configuredLanguageId).Id;
        CurrentLanguageId = AppLocalizationCatalog.ResolveEffectiveLanguageId(ConfiguredLanguageId);
    }

    public static string T(string zhCnText) => AppLocalizationCatalog.Translate(zhCnText, CurrentLanguageId);

    public static string Format(string zhCnFormat, params object?[] values) =>
        AppLocalizationCatalog.Format(zhCnFormat, CurrentLanguageId, values);

    public static void SetText(TextBlock textBlock, string zhCnText)
    {
        var translated = T(zhCnText);
        textBlock.SetValue(OriginalPrimaryProperty, zhCnText);
        textBlock.SetValue(LastAppliedPrimaryProperty, translated);
        textBlock.Text = translated;
    }

    public static void SetInfoBarText(InfoBar infoBar, string title, string message)
    {
        infoBar.Title = title;
        infoBar.Message = message;
        TranslateSingleElement(infoBar, CurrentLanguageId);
    }

    /// <summary>
    /// Localizes a dynamically built <see cref="MenuFlyout"/> (including nested submenus and tooltips).
    /// </summary>
    public static void ApplyToMenuFlyout(MenuFlyout? flyout, string? languageId = null)
    {
        if (flyout is null) return;
        ApplyToMenuFlyoutItems(flyout.Items, languageId);
    }

    /// <summary>
    /// Localizes dynamically added <see cref="MenuFlyoutItemBase"/> items (e.g. inside an async submenu).
    /// </summary>
    public static void ApplyToMenuFlyoutItems(IList<MenuFlyoutItemBase>? items, string? languageId = null)
    {
        if (items is null || items.Count == 0) return;
        var lang = AppLocalizationCatalog.ResolveEffectiveLanguageId(languageId ?? CurrentLanguageId);
        var stack = new Stack<DependencyObject>();
        PushMenuFlyoutItems(items, stack);
        while (stack.Count > 0)
        {
            TranslateSingleElement(stack.Pop(), lang);
        }
    }

    /// <summary>
    /// Ensures dynamically materialized or recycled <see cref="ItemsRepeater"/> cards are immediately localized.
    /// </summary>
    public static void AttachDynamicContainer(ItemsRepeater? repeater)
    {
        if (repeater is null) return;
        if (HookedRepeaters.TryGetValue(repeater, out _)) return;
        HookedRepeaters.Add(repeater, new object());
        repeater.ElementPrepared += (_, args) =>
        {
            ApplyToElementTree(args.Element, CurrentLanguageId);

            if (!string.Equals(AppFontService.CurrentFontId, AppFontService.SystemFontId, StringComparison.Ordinal))
            {
                AppFontService.ApplyToElementTree(args.Element);
            }
        };
    }

    public static void AttachDynamicContainer(ListViewBase list)
    {
        if (HookedLists.TryGetValue(list, out _)) return;
        HookedLists.Add(list, new object());
        list.ContainerContentChanging += (sender, args) =>
        {
            if (args.InRecycleQueue) return;
            var container = args.ItemContainer;
            var item = args.Item;
            // Apply after data bindings populate this container, if it still represents the same row.
            container.DispatcherQueue.TryEnqueue(() =>
            {
                if (!ReferenceEquals(sender.ItemFromContainer(container), item) ||
                    container.ContentTemplateRoot is not DependencyObject root)
                {
                    return;
                }

                ApplyToElementTree(root);
                AppFontService.ApplyToElementTree(root);
            });
        };
    }

    public static void ApplyToElementTree(DependencyObject? root, string? languageId = null)
    {
        if (root is null) return;
        var lang = AppLocalizationCatalog.ResolveEffectiveLanguageId(languageId ?? CurrentLanguageId);

        var visited = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        var combosToRefresh = new List<ComboBox>();
        stack.Push(root);

        var prevApplying = IsApplyingLanguage;
        IsApplyingLanguage = true;
        try
        {
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (!visited.Add(current)) continue;
                if (current is FrameworkElement fe && ShouldPreserveLanguage(fe))
                {
                    continue;
                }

                TranslateSingleElement(current, lang);

                // ---- Logical Tree traversal (reaches Collapsed subpanels, ScrollViewers, Flyouts, etc.) ----
                if (current is NavigationView navView)
                {
                    foreach (var item in navView.MenuItems.OfType<DependencyObject>()) stack.Push(item);
                    foreach (var item in navView.FooterMenuItems.OfType<DependencyObject>()) stack.Push(item);
                    if (navView.SettingsItem is DependencyObject settingsItem) stack.Push(settingsItem);
                    if (navView.PaneHeader is DependencyObject paneHeader) stack.Push(paneHeader);
                    if (navView.PaneFooter is DependencyObject paneFooter) stack.Push(paneFooter);
                    if (navView.Content is DependencyObject navContent) stack.Push(navContent);
                }
                else if (current is SelectorBar selectorBar)
                {
                    foreach (var item in selectorBar.Items) stack.Push(item);
                }
                else if (current is ComboBox comboBox)
                {
                    var anyItemChanged = false;
                    foreach (var item in comboBox.Items.OfType<DependencyObject>())
                    {
                        if (TranslateSingleElement(item, lang))
                        {
                            anyItemChanged = true;
                        }
                        visited.Add(item);
                    }

                    if (anyItemChanged && comboBox.SelectedIndex >= 0)
                    {
                        combosToRefresh.Add(comboBox);
                    }
                }
                else if (current is ItemsControl itemsControl)
                {
                    foreach (var item in itemsControl.Items.OfType<DependencyObject>()) stack.Push(item);
                }

                if (current is Panel panel)
                {
                    foreach (var child in panel.Children)
                    {
                        stack.Push(child);
                    }
                }
                else if (current is Border border && border.Child is not null)
                {
                    stack.Push(border.Child);
                }
                else if (current is Viewbox viewbox && viewbox.Child is not null)
                {
                    stack.Push(viewbox.Child);
                }
                else if (current is ContentPresenter presenter && presenter.Content is DependencyObject presenterChild)
                {
                    stack.Push(presenterChild);
                }
                else if (current is UserControl userControl && userControl.Content is not null)
                {
                    stack.Push(userControl.Content);
                }
                else if (current is ContentControl contentControl && contentControl.Content is DependencyObject contentChild)
                {
                    stack.Push(contentChild);
                }

                if (current is Expander expander)
                {
                    if (expander.Header is DependencyObject expHeader) stack.Push(expHeader);
                    if (expander.Content is DependencyObject expContent) stack.Push(expContent);
                }

                if (current is Button button && button.Flyout is not null)
                {
                    PushFlyout(button.Flyout, stack);
                }
                else if (current is SplitButton splitButton && splitButton.Flyout is not null)
                {
                    PushFlyout(splitButton.Flyout, stack);
                }
                else if (current is InfoBar infoBar && infoBar.ActionButton is DependencyObject actionBtn)
                {
                    stack.Push(actionBtn);
                }

                if (current is ItemsRepeater repeater)
                {
                    AttachDynamicContainer(repeater);
                }

                // ---- Visual Tree traversal (reaches realized DataTemplates & control templates) ----
                var childCount = VisualTreeHelper.GetChildrenCount(current);
                for (var i = 0; i < childCount; i++)
                {
                    stack.Push(VisualTreeHelper.GetChild(current, i));
                }
            }

            // Force closed ComboBoxes to re-render their selected item text immediately without restarting.
            foreach (var cb in combosToRefresh)
            {
                try
                {
                    var idx = cb.SelectedIndex;
                    if (idx >= 0 && idx < cb.Items.Count)
                    {
                        cb.SelectedIndex = -1;
                        cb.SelectedIndex = idx;
                    }
                }
                catch
                {
                }
            }
        }
        finally
        {
            IsApplyingLanguage = prevApplying;
        }
    }

    public static void ApplyToDialog(ContentDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        var lang = CurrentLanguageId;
        if (string.Equals(lang, AppLocalizationCatalog.SimplifiedChineseId, StringComparison.Ordinal))
        {
            return;
        }

        if (dialog.Title is string titleText)
        {
            dialog.Title = AppLocalizationCatalog.Translate(titleText, lang);
        }

        if (!string.IsNullOrEmpty(dialog.PrimaryButtonText))
        {
            dialog.PrimaryButtonText = AppLocalizationCatalog.Translate(dialog.PrimaryButtonText, lang);
        }

        if (!string.IsNullOrEmpty(dialog.SecondaryButtonText))
        {
            dialog.SecondaryButtonText = AppLocalizationCatalog.Translate(dialog.SecondaryButtonText, lang);
        }

        if (!string.IsNullOrEmpty(dialog.CloseButtonText))
        {
            dialog.CloseButtonText = AppLocalizationCatalog.Translate(dialog.CloseButtonText, lang);
        }

        if (dialog.Content is string bodyText)
        {
            dialog.Content = AppLocalizationCatalog.Translate(bodyText, lang);
        }
        else if (dialog.Content is DependencyObject contentRoot)
        {
            ApplyToElementTree(contentRoot, lang);
        }
    }

    private static void PushFlyout(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase flyout, Stack<DependencyObject> stack)
    {
        if (flyout is MenuFlyout menuFlyout)
        {
            PushMenuFlyoutItems(menuFlyout.Items, stack);
        }
        else if (flyout is Flyout contentFlyout && contentFlyout.Content is DependencyObject flyoutContent)
        {
            stack.Push(flyoutContent);
        }
    }

    private static void PushMenuFlyoutItems(IList<MenuFlyoutItemBase> items, Stack<DependencyObject> stack)
    {
        foreach (var item in items)
        {
            stack.Push(item);
            if (item is MenuFlyoutSubItem sub)
            {
                PushMenuFlyoutItems(sub.Items, stack);
            }
        }
    }

    private static bool TranslateSingleElement(DependencyObject obj, string lang)
    {
        var anyChanged = false;
        if (ToolTipService.GetToolTip(obj) is string tooltipStr)
        {
            anyChanged |= TranslateProp(obj, tooltipStr, v => ToolTipService.SetToolTip(obj, v), OriginalToolTipProperty, LastAppliedToolTipProperty, lang);
        }

        switch (obj)
        {
            case TextBlock tb:
                if (tb.FontFamily?.Source is string ff &&
                    (ff.Contains("Consolas", StringComparison.OrdinalIgnoreCase) ||
                     ff.Contains("Cascadia", StringComparison.OrdinalIgnoreCase) ||
                     ff.Contains("Mono", StringComparison.OrdinalIgnoreCase)))
                {
                    break;
                }

                anyChanged |= TranslateProp(obj, tb.Text, v => tb.Text = v, OriginalPrimaryProperty, LastAppliedPrimaryProperty, lang);
                break;

            case NavigationViewItem nvi:
                if (nvi.Content is string nviContent)
                {
                    var recorded = obj.GetValue(OriginalPrimaryProperty) as string;
                    if (recorded is null)
                    {
                        recorded = string.Equals(nviContent, "Settings", StringComparison.OrdinalIgnoreCase) ? "设置" : nviContent;
                        obj.SetValue(OriginalPrimaryProperty, recorded);
                    }

                    var next = AppLocalizationCatalog.Translate(recorded, lang);
                    if (!string.Equals(nviContent, next, StringComparison.Ordinal))
                    {
                        nvi.Content = next;
                        anyChanged = true;
                    }
                    obj.SetValue(LastAppliedPrimaryProperty, next);
                }
                break;

            case SelectorBarItem sbi:
                anyChanged |= TranslateProp(obj, sbi.Text, v => sbi.Text = v, OriginalPrimaryProperty, LastAppliedPrimaryProperty, lang);
                break;

            case MenuFlyoutItem mfi:
                anyChanged |= TranslateProp(obj, mfi.Text, v => mfi.Text = v, OriginalPrimaryProperty, LastAppliedPrimaryProperty, lang);
                break;

            case MenuFlyoutSubItem mfsi:
                anyChanged |= TranslateProp(obj, mfsi.Text, v => mfsi.Text = v, OriginalPrimaryProperty, LastAppliedPrimaryProperty, lang);
                break;

            case SplitButton sb:
                if (sb.Content is string sbText)
                {
                    anyChanged |= TranslateProp(obj, sbText, v => sb.Content = v, OriginalPrimaryProperty, LastAppliedPrimaryProperty, lang);
                }
                break;

            case ComboBox cb:
                if (cb.Header is string cbHeader)
                {
                    anyChanged |= TranslateProp(obj, cbHeader, v => cb.Header = v, OriginalHeaderProperty, LastAppliedHeaderProperty, lang);
                }
                anyChanged |= TranslateProp(obj, cb.PlaceholderText, v => cb.PlaceholderText = v, OriginalPlaceholderProperty, LastAppliedPlaceholderProperty, lang);
                break;

            case ComboBoxItem cbi:
                if (cbi.Content is string cbiContent)
                {
                    anyChanged |= TranslateProp(obj, cbiContent, v => cbi.Content = v, OriginalPrimaryProperty, LastAppliedPrimaryProperty, lang);
                }
                break;

            case TextBox textBox:
                if (textBox.Header is string tbHeader)
                {
                    anyChanged |= TranslateProp(obj, tbHeader, v => textBox.Header = v, OriginalHeaderProperty, LastAppliedHeaderProperty, lang);
                }
                anyChanged |= TranslateProp(obj, textBox.PlaceholderText, v => textBox.PlaceholderText = v, OriginalPlaceholderProperty, LastAppliedPlaceholderProperty, lang);
                break;

            case PasswordBox pwBox:
                if (pwBox.Header is string pwHeader)
                {
                    anyChanged |= TranslateProp(obj, pwHeader, v => pwBox.Header = v, OriginalHeaderProperty, LastAppliedHeaderProperty, lang);
                }
                anyChanged |= TranslateProp(obj, pwBox.PlaceholderText, v => pwBox.PlaceholderText = v, OriginalPlaceholderProperty, LastAppliedPlaceholderProperty, lang);
                break;

            case AutoSuggestBox asb:
                if (asb.Header is string asbHeader)
                {
                    anyChanged |= TranslateProp(obj, asbHeader, v => asb.Header = v, OriginalHeaderProperty, LastAppliedHeaderProperty, lang);
                }
                anyChanged |= TranslateProp(obj, asb.PlaceholderText, v => asb.PlaceholderText = v, OriginalPlaceholderProperty, LastAppliedPlaceholderProperty, lang);
                break;

            case NumberBox nb:
                if (nb.Header is string nbHeader)
                {
                    anyChanged |= TranslateProp(obj, nbHeader, v => nb.Header = v, OriginalHeaderProperty, LastAppliedHeaderProperty, lang);
                }
                break;

            case ToggleSwitch ts:
                if (ts.Header is string tsHeader)
                {
                    anyChanged |= TranslateProp(obj, tsHeader, v => ts.Header = v, OriginalHeaderProperty, LastAppliedHeaderProperty, lang);
                }
                if (ts.OnContent is string tsOn)
                {
                    anyChanged |= TranslateProp(obj, tsOn, v => ts.OnContent = v, OriginalSecondaryProperty, LastAppliedSecondaryProperty, lang);
                }
                if (ts.OffContent is string tsOff)
                {
                    anyChanged |= TranslateProp(obj, tsOff, v => ts.OffContent = v, OriginalTertiaryProperty, LastAppliedTertiaryProperty, lang);
                }
                break;

            case InfoBar ib:
                if (ib.GetValue(InfoBarTextHookedProperty) is not true)
                {
                    ib.SetValue(InfoBarTextHookedProperty, true);
                    ib.RegisterPropertyChangedCallback(InfoBar.TitleProperty, OnInfoBarTextChanged);
                    ib.RegisterPropertyChangedCallback(InfoBar.MessageProperty, OnInfoBarTextChanged);
                }

                anyChanged |= TranslateInfoBarText(ib, InfoBar.TitleProperty, lang);
                anyChanged |= TranslateInfoBarText(ib, InfoBar.MessageProperty, lang);
                break;

            case ContentControl cc:
                if (cc.Content is string ccText)
                {
                    anyChanged |= TranslateProp(obj, ccText, v => cc.Content = v, OriginalPrimaryProperty, LastAppliedPrimaryProperty, lang);
                }
                break;
        }

        return anyChanged;
    }

    private static void OnInfoBarTextChanged(DependencyObject sender, DependencyProperty property)
    {
        if (!IsApplyingLanguage && sender is InfoBar infoBar && !ShouldPreserveLanguage(infoBar))
        {
            TranslateInfoBarText(infoBar, property, CurrentLanguageId);
        }
    }

    private static bool TranslateInfoBarText(InfoBar infoBar, DependencyProperty property, string lang)
    {
        var isTitle = property == InfoBar.TitleProperty;
        return TranslateProp(
            infoBar,
            infoBar.GetValue(property) as string,
            value => infoBar.SetValue(property, value),
            isTitle ? OriginalPrimaryProperty : OriginalSecondaryProperty,
            isTitle ? LastAppliedPrimaryProperty : LastAppliedSecondaryProperty,
            lang);
    }

    private static bool TranslateProp(
        DependencyObject obj,
        string? currentValue,
        Action<string> setter,
        DependencyProperty originalProperty,
        DependencyProperty lastAppliedProperty,
        string lang)
    {
        var recorded = obj.GetValue(originalProperty) as string;
        var lastApplied = obj.GetValue(lastAppliedProperty) as string;
        var source = AppLocalizationCatalog.ResolveSourceText(currentValue, recorded, lastApplied);
        if (source is null)
        {
            // A code or binding update takes precedence over the cached placeholder.
            if (recorded is not null)
            {
                obj.ClearValue(originalProperty);
                obj.ClearValue(lastAppliedProperty);
            }

            return false;
        }

        if (!string.Equals(source, recorded, StringComparison.Ordinal))
        {
            obj.SetValue(originalProperty, source);
        }

        var translated = AppLocalizationCatalog.Translate(source, lang);
        obj.SetValue(lastAppliedProperty, translated);
        if (!string.Equals(currentValue, translated, StringComparison.Ordinal))
        {
            setter(translated);
            return true;
        }

        return false;
    }

    private static bool ShouldPreserveLanguage(FrameworkElement fe) =>
        fe.Tag is string tag &&
        (string.Equals(tag, "LangPreserve", StringComparison.Ordinal) ||
         string.Equals(tag, "FontPreviewPreserve", StringComparison.Ordinal));

}
