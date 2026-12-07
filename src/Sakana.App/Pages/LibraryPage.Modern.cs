using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Sakana.App.Services;
using Windows.System;

namespace Sakana.App.Pages;

public sealed partial class LibraryPage
{
    private const double LibraryFilterMaximumHeight = 492;
    private Border? _returnedInstanceCard;

    private void LibraryFilterFlyout_Opening(object sender, object e)
    {
        if (XamlRoot is not { Content: UIElement root } xamlRoot) return;

        // Leave room under the anchor so a short window doesn't force the popup to either side.
        var anchorBottom = FilterFlyoutButton.TransformToVisual(root)
            .TransformPoint(new Windows.Foundation.Point(0, FilterFlyoutButton.ActualHeight)).Y;
        LibraryFilterScrollViewer.MaxHeight = Math.Clamp(xamlRoot.Size.Height - anchorBottom - 12, 1, LibraryFilterMaximumHeight);
        AutomationProperties.SetName(LibraryFilterScrollViewer, AppLanguageService.T("筛选与排序"));
    }

    private void LibraryToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = LibraryToolbar.ActualWidth;
        if (width <= 0) return;

        // Measure the virtualized rows at the same content width as the toolbar.
        LibraryScrollContent.Width = width;

        var wide = width >= 900;
        LibraryWideActions.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        LibraryOverflowButton.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;

        var remaining = width - LibraryToolbarActions.ActualWidth - LibraryToolbar.ColumnSpacing;
        var separateSearchRow = remaining < 216;
        Grid.SetRow(LibrarySearchTools, separateSearchRow ? 1 : 0);
        Grid.SetColumn(LibrarySearchTools, separateSearchRow ? 0 : 1);
        Grid.SetColumnSpan(LibrarySearchTools, separateSearchRow ? 2 : 1);
        LibrarySearchTools.Width = Math.Min(348, separateSearchRow ? width : remaining);
        LibrarySearchTools.Margin = new Thickness(0, separateSearchRow ? 6 : 0, 0, 0);
    }

    internal void RefreshModernLibraryLanguage()
    {
        if (!_modernViewReady) return;
        AutomationProperties.SetName(GridViewButton, AppLanguageService.T("卡片网格视图"));
        AutomationProperties.SetName(ListViewButton, AppLanguageService.T("紧凑列表视图"));
        AutomationProperties.SetName(LibraryImportButton, AppLanguageService.T("导入"));
        AutomationProperties.SetName(LibraryBrowsePacksButton, AppLanguageService.T("在线浏览整合包"));
        AutomationProperties.SetName(LibraryOverflowButton, AppLanguageService.T("更多操作"));
        AutomationProperties.SetName(FilterFlyoutButton, AppLanguageService.T("筛选与排序"));
        UpdateActiveLibraryFilters();
        UpdateLibraryCountText();
    }

    private void UpdateLibraryCountText()
    {
        var total = ViewModel.Profiles.Count;
        var visible = ViewModel.VisibleProfiles.Count;
        LibraryCountText.Text = visible == total
            ? AppLanguageService.Format("{0} 个实例", total)
            : AppLanguageService.Format("显示 {0} / {1} 个实例", visible, total);
    }

    private void UpdateActiveLibraryFilters()
    {
        UpdateFilterChip(LoaderFilterChip, LoaderFilterComboBox);
        UpdateFilterChip(StateFilterChip, StateFilterComboBox);
        UpdateFilterChip(GroupFilterChip, GroupFilterComboBox, preserveName: true);
        UpdateFilterChip(TagFilterChip, TagFilterComboBox, preserveName: true);
        UpdateFilterChip(SortFilterChip, SortFilterComboBox, defaultTag: "created-desc");
    }

    private static void UpdateFilterChip(Button chip, ComboBox filter, string defaultTag = "", bool preserveName = false)
    {
        var tag = GetFilterTag(filter);
        if (string.IsNullOrWhiteSpace(tag) || tag == defaultTag ||
            filter.SelectedItem is not ComboBoxItem { Content: string label })
        {
            chip.Visibility = Visibility.Collapsed;
            return;
        }

        if (!preserveName) label = AppLanguageService.T(label);
        var removeLabel = AppLanguageService.Format("移除筛选：{0}", label);
        chip.CommandParameter = filter;
        chip.Content = label;
        AutomationProperties.SetName(chip, removeLabel);
        ToolTipService.SetToolTip(chip, removeLabel);
        chip.Visibility = Visibility.Visible;
    }

    private void RemoveLibraryFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: ComboBox filter }) return;

        FilterFlyoutButton.Focus(FocusState.Programmatic);
        filter.SelectedIndex = 0;
    }

    private int FindVisibleProfileIndex(Guid profileId)
    {
        for (var index = 0; index < ViewModel.VisibleProfiles.Count; index++)
        {
            if (ViewModel.VisibleProfiles[index].Id == profileId) return index;
        }
        return -1;
    }

    private void InstanceTitle_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid profileId }) return;
        if (e.Key is not (VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right)) return;
        if (!_isGridView && e.Key is (VirtualKey.Left or VirtualKey.Right)) return;

        var index = FindVisibleProfileIndex(profileId);
        if (index < 0) return;

        var columns = 1;
        if (ProfileItems.Layout is UniformGridLayout grid)
        {
            columns = Math.Max(1, (int)((ProfileItems.ActualWidth + grid.MinColumnSpacing) / (grid.MinItemWidth + grid.MinColumnSpacing)));
        }
        var offset = e.Key switch
        {
            VirtualKey.Up => -columns,
            VirtualKey.Down => columns,
            VirtualKey.Left => -1,
            _ => 1
        };

        e.Handled = true;
        FocusModernProfile(index + offset);
    }

    private bool FocusModernProfile(int index, bool highlight = false)
    {
        if (index < 0 || index >= ViewModel.VisibleProfiles.Count) return false;
        if (ProfileItems.GetOrCreateElement(index) is not Border card ||
            card.FindName("InstanceTitleButton") is not Button title) return false;

        card.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        ModernLibrary.UpdateLayout();
        if (!title.Focus(FocusState.Keyboard)) return false;
        if (highlight) _ = HighlightReturnedInstanceAsync(card);
        return true;
    }

    private async Task HighlightReturnedInstanceAsync(Border card)
    {
        _returnedInstanceCard = card;
        card.BorderBrush = GetThemeBrush("SakanaAccentBrush");
        card.Background = GetThemeBrush("SakanaAccentSoftBrush");
        await Task.Delay(TimeSpan.FromSeconds(1.8));
        if (_returnedInstanceCard == card) ClearReturnedInstanceHighlight(card);
    }

    private void ProfileItems_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs e)
    {
        if (e.Element is Border card && card == _returnedInstanceCard) ClearReturnedInstanceHighlight(card);
    }

    private void ClearReturnedInstanceHighlight(Border card)
    {
        _returnedInstanceCard = null;
        card.ClearValue(Border.BorderBrushProperty);
        card.ClearValue(Border.BackgroundProperty);
    }
}
