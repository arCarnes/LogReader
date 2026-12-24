namespace LogReader.Tests;

public class SettingsLayoutTests
{
    [Fact]
    public void MainWindowXaml_DoesNotExposeStandaloneDateRollingPatternsButton()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\MainWindow.xaml"));

        Assert.DoesNotContain("Content=\"Date Rolling Patterns\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindowXaml_DoesNotExposeTopLevelFileOrHotkeysMenus()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\MainWindow.xaml"));

        Assert.DoesNotContain("Header=\"_File\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"_Hotkeys\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindowXaml_UsesTheSameOpenCommandForToolbarAndShortcut()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\MainWindow.xaml"));

        Assert.Contains("Content=\"Open Log Files\" Command=\"{Binding OpenFileCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Key=\"O\" Modifiers=\"Ctrl\" Command=\"{Binding OpenFileCommand}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Command=\"{Binding OpenFileCommand}\" IsEnabled=\"{Binding AreLoadAffectingActionsEnabled}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Import View\" Command=\"{Binding ImportViewCommand}\" IsEnabled=\"{Binding AreLoadAffectingActionsEnabled}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindowXaml_UsesLargerInvisibleHitTargetForSearchSplitter()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\MainWindow.xaml"));

        Assert.Contains("DragCompleted=\"SearchSplitter_DragCompleted\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Height=\"10\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Margin=\"0,-5,0,-5\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Background=\"Transparent\"", xaml, StringComparison.Ordinal);
        Assert.Contains("<GridSplitter.Template>", xaml, StringComparison.Ordinal);
        Assert.Contains("Height=\"1\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding IsSearchPanelOpen}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ToggleSearchPanelCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Open search pane\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Collapse search pane\"", xaml, StringComparison.Ordinal);
        Assert.Contains("<RowDefinition Height=\"14\"/>", xaml, StringComparison.Ordinal);
        Assert.Contains("<view:SearchWorkspaceView x:Name=\"SearchWorkspace\">", xaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Grid.Row\" Value=\"1\"/>", xaml, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,0,0,1\"", xaml, StringComparison.Ordinal);
        Assert.Contains("FontFamily=\"Segoe MDL2 Assets\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"&#xE721;\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsSearchPaneRailSnapEnabled", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<TextBlock Text=\"Search\"/>", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindowXaml_UsesLargerInvisibleHitTargetForGroupsSplitter()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\MainWindow.xaml"));

        Assert.Contains("DragCompleted=\"GroupsSplitter_DragCompleted\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"10\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Margin=\"-5,0,-5,0\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Background=\"Transparent\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ResizeDirection=\"Columns\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"1\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsDashboardPaneRailSnapEnabled", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Key=\"D1\" Modifiers=\"Ctrl\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsWindowXaml_ContainsDateRollingReplacementPatternsSection()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\SettingsWindow.xaml"));

        Assert.Contains("Date Rolling Replacement Patterns", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Regex\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Daily filename format", xaml, StringComparison.Ordinal);
        Assert.Contains("+ Add Pattern", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Import...\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ImportSettingsCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Export...\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ExportSettingsCommand}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsWindowXaml_ContainsLogFontSizeSelector()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\SettingsWindow.xaml"));

        Assert.Contains("SelectedItem=\"{Binding LogFontFamily, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{x:Static vm:SettingsViewModel.LogFontSizeOptions}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SelectedItem=\"{Binding LogFontSize, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsWindowXaml_ContainsAppearanceControls()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\SettingsWindow.xaml"));

        Assert.Contains("Text=\"Appearance\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SelectedItem=\"{Binding DashboardFontSize, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsChecked=\"{Binding IsDefaultTheme, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsChecked=\"{Binding IsEasyReadingTheme, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsChecked=\"{Binding IsDarkTheme, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DashboardTreeViewXaml_UsesAppearanceFontResourcesForNamesAndFiles()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\DashboardTreeView.xaml"));

        Assert.Contains("FontSize=\"{DynamicResource DashboardPrimaryFontSizeResource}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("FontSize=\"{DynamicResource DashboardMemberFontSizeResource}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("FontSize=\"{DynamicResource DashboardDetailFontSizeResource}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsWindowXaml_DoesNotExposePaneRailSnapSettings()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\SettingsWindow.xaml"));

        Assert.Contains("Text=\"UI Elements\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Search results\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Enable dashboard pane rail and snap behavior", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Enable search pane rail and snap behavior", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EnableDashboardPaneRailSnapBehavior", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EnableSearchPaneRailSnapBehavior", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ControlsWindowXaml_ShowsDashboardPaneHotkey()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\ControlsWindow.xaml"));

        Assert.DoesNotContain("Ctrl+1", xaml, StringComparison.Ordinal);
        Assert.Contains("F10", xaml, StringComparison.Ordinal);
        Assert.Contains("Toggle Dashboards pane", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("disabled in settings", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsDashboardPaneRailSnapEnabled", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsWindowXaml_DoesNotExposeLineNumberVisibility()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\SettingsWindow.xaml"));

        Assert.DoesNotContain("Show line numbers", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ShowLineNumbers", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsWindowXaml_DoesNotExposeDashboardLoadConcurrencySelector()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\SettingsWindow.xaml"));

        Assert.DoesNotContain("Dashboard load concurrency", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("DashboardLoadConcurrencyOptions", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("DashboardLoadConcurrency", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Safe default: 4", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void LogViewportViewXaml_RecalculatesViewportOnSizeChanges()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\LogViewportView.xaml"));

        Assert.Contains("SizeChanged=\"LogListBox_SizeChanged\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Loaded=\"LogListBox_Loaded\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Unloaded=\"LogListBox_Unloaded\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void LogViewportViewXaml_ReservesHorizontalScrollbarSpace()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\LogViewportView.xaml"));

        Assert.Contains("ScrollViewer.HorizontalScrollBarVisibility=\"Visible\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void LogViewportViewXaml_BindsRowsToStableHorizontalContentWidth()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\LogViewportView.xaml"));

        Assert.Contains(
            "MinWidth=\"{Binding DataContext.HorizontalContentMinWidth, RelativeSource={RelativeSource AncestorType=ListBox}}\"",
            xaml,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DashboardTreeViewXaml_ScrollsAdHocMembersWithoutNestedDashboardFileScrollbar()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\DashboardTreeView.xaml"));

        Assert.Contains("<ScrollViewer DockPanel.Dock=\"Top\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MaxHeight=\"240\"", xaml, StringComparison.Ordinal);
        Assert.Contains("HorizontalScrollBarVisibility=\"Disabled\"", xaml, StringComparison.Ordinal);
        Assert.Contains("VerticalScrollBarVisibility=\"Auto\"", xaml, StringComparison.Ordinal);
        Assert.Contains("<ItemsControl ItemsSource=\"{Binding AdHocMemberFiles}\">", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding MemberFiles}\"", xaml, StringComparison.Ordinal);
        Assert.Equal(
            1,
            CountOccurrences(xaml, "ScrollViewer.VerticalScrollBarVisibility=\"Auto\""));
        Assert.Contains("ScrollViewer.VerticalScrollBarVisibility=\"Disabled\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsDashboardPaneRailSnapEnabled", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DashboardTreeViewXaml_DebouncesFilterTyping()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\DashboardTreeView.xaml"));

        Assert.Contains(
            "Text=\"{Binding DashboardTreeFilter, UpdateSourceTrigger=PropertyChanged, Delay=200}\"",
            xaml,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TabStripViewXaml_UsesVirtualizingHorizontalItemsHost()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\TabStripView.xaml"));

        Assert.Contains("ScrollViewer.CanContentScroll=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("VirtualizingPanel.IsVirtualizing=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("VirtualizingStackPanel Orientation=\"Horizontal\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MaxWidth\" Value=\"165\"", xaml, StringComparison.Ordinal);
        Assert.Contains("HorizontalContentAlignment\" Value=\"Stretch\"", xaml, StringComparison.Ordinal);
        Assert.Contains("<ColumnDefinition Width=\"*\"/>", xaml, StringComparison.Ordinal);
        Assert.Contains("Grid.Column=\"2\"", xaml, StringComparison.Ordinal);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<StackPanel Orientation=\"Horizontal\"/>", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DashboardTreeViewXaml_UsesErrorCountTagInsteadOfDashboardRowTint()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\DashboardTreeView.xaml"));

        Assert.DoesNotContain("<Border BorderBrush=\"{StaticResource AppBorderBrush}\" BorderThickness=\"0,0,1,0\">", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding ErrorCountTag}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Bulk add files\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding HasErroredMemberFiles}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Binding=\"{Binding HasMemberErrors}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Binding=\"{Binding HasOnlyErroredMembers}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Value=\"#FFD966\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Value=\"#F4A6A3\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DashboardTreeViewXaml_RevealsRowActionsOnHoverOrSelectionWithoutAutoWidth()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\DashboardTreeView.xaml"));

        Assert.DoesNotContain("MouseLeftButtonDown=\"GroupName_MouseDown\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"RenameGroup_Click\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding IsMouseOver, ElementName=GroupRowGrid}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"GroupRowGrid\" Margin=\"{Binding RowIndentMargin}\" Background=\"Transparent\"", xaml, StringComparison.Ordinal);
        Assert.Contains("<Condition Binding=\"{Binding IsSelected}\" Value=\"True\"/>", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<StackPanel Grid.Column=\"3\" Orientation=\"Horizontal\">", xaml, StringComparison.Ordinal);
        Assert.Contains("<Border Grid.Column=\"3\"", xaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Width\" Value=\"98\"/>", xaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Width\" Value=\"74\"/>", xaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Opacity\" Value=\"0\"/>", xaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"IsHitTestVisible\" Value=\"False\"/>", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DashboardTreeViewXaml_ContainsDashboardReloadAndUnloadButNoMemberReloadActions()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\DashboardTreeView.xaml"));

        Assert.Contains("Header=\"Reload Dashboard\" Command=\"{Binding DataContext.ReloadDashboardCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"Unload Dashboard\" Command=\"{Binding DataContext.UnloadDashboardCommand", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ReloadDashboardFileDashboard_Click", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ReloadDashboardFile_Click", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"Reload File\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AreLoadAffectingActionsEnabled", xaml, StringComparison.Ordinal);
        Assert.Contains("<controls:DashboardMemberRowPanel Cursor=\"Hand\"", xaml, StringComparison.Ordinal);
        Assert.Contains("controls:DashboardMemberRowPanel.ElementRole=\"Primary\"", xaml, StringComparison.Ordinal);
        Assert.Contains("controls:DashboardMemberRowPanel.ElementRole=\"Host\" Text=\"{Binding HostName}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("controls:DashboardMemberRowPanel.ElementRole=\"Separator\"", xaml, StringComparison.Ordinal);
        Assert.Contains("controls:DashboardMemberRowPanel.ElementRole=\"Size\" Text=\"{Binding FileSizeText}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Background=\"{DynamicResource AppDividerBrush}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("MinWidth=\"120\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ElementName=DashboardMemberFileRow, Converter={StaticResource LessThan}", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ElementName=AdHocMemberFileRow, Converter={StaticResource LessThan}", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DashboardTreeViewXaml_ContainsDashboardCopyActions()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\DashboardTreeView.xaml"));

        Assert.Contains("Header=\"Duplicate Dashboard\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"Duplicate Folder\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"Copy Files To...\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"Copy to Dashboard...\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DashboardTreeViewXaml_UsesExpandableAdHocSectionWithDividerAndClearAction()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\DashboardTreeView.xaml"));

        Assert.Contains("MouseLeftButtonDown=\"AdHocExpand_MouseDown\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding AdHocMemberFiles}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"Clear Ad Hoc Files\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"ClearAdHocFiles_Click\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MouseLeftButtonUp=\"OpenAdHocMemberFile_Click\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"CloseAdHocMemberFile_Click\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding IsActiveDisplayed}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding IsBatchSelected}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IsHighlighted", xaml, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"FontWeight\" Value=\"Bold\"/>", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AdHocSectionDivider\"", xaml, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"{DynamicResource AppBorderBrush}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,1,0,0\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SearchWorkspaceViewXaml_UsesDedicatedResultsHeaderTextAndCompactStatusBindings()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\SearchWorkspaceView.xaml"));

        Assert.Contains("Text=\"{Binding ResultsHeaderText}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Filter Main Viewport\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Applies before search", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Monitor New Matches\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ToggleMonitoringNewMatchesCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsChecked=\"{Binding IsMonitorNewMatchesChecked, Mode=OneWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("FontSize=\"{DynamicResource LogViewportFontSizeResource}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("FontFamily=\"{DynamicResource LogFontFamilyResource}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("<ColumnDefinition Width=\"Auto\" MinWidth=\"48\"/>", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<ColumnDefinition Width=\"60\"/>", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Border BorderBrush=\"{StaticResource AppBorderBrush}\" BorderThickness=\"0,1,0,0\">", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Search\"", xaml, StringComparison.Ordinal);
        Assert.Equal(0, CountOccurrences(xaml, "Text=\"Order:\""));
        Assert.Equal(0, CountOccurrences(xaml, "Content=\"Ascending\""));
        Assert.Equal(0, CountOccurrences(xaml, "Content=\"Descending\""));
        Assert.Equal(2, CountOccurrences(xaml, "Text=\"{Binding StatusText}\""));
        Assert.DoesNotContain("Grid.Row=\"1\" Grid.ColumnSpan=\"5\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Grid.Row=\"1\" Grid.ColumnSpan=\"4\"", xaml, StringComparison.Ordinal);
        Assert.Equal(1, CountOccurrences(xaml, "Style=\"{StaticResource DisclosureExpanderStyle}\""));
        Assert.Equal(2, CountOccurrences(xaml, "Content=\"{Binding SearchExecuteButtonText}\""));
        Assert.Equal(2, CountOccurrences(xaml, "Content=\"{Binding SearchActionButtonText}\""));
        Assert.Equal(2, CountOccurrences(xaml, "Command=\"{Binding SearchActionButtonCommand}\""));
        Assert.DoesNotContain("Content=\"Snapshot + Tail\"", xaml, StringComparison.Ordinal);
        Assert.Equal(0, CountOccurrences(xaml, "Content=\"Cancel\""));
        Assert.Equal(0, CountOccurrences(xaml, "Content=\"Clear\""));
    }

    [Fact]
    public void SearchWorkspaceViewXaml_DisablesSearchAndFilterActionsDuringDashboardLoad()
    {
        var xaml = File.ReadAllText(GetRepoFilePath(@"LogReader.App\Views\SearchWorkspaceView.xaml"));

        Assert.Contains("IsEnabled=\"{Binding AreTargetAndSourceToggleEnabled}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding AreExecutionControlsEnabled}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding IsSearchActionButtonEnabled}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding AreResultsInteractionEnabled}\"", xaml, StringComparison.Ordinal);
    }

    private static string GetRepoFilePath(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null && !File.Exists(Path.Combine(current.FullName, "LogReader.sln")))
            current = current.Parent;

        Assert.NotNull(current);
        return Path.Combine(current!.FullName, relativePath);
    }

    private static int CountOccurrences(string input, string value)
    {
        var count = 0;
        var startIndex = 0;
        while ((startIndex = input.IndexOf(value, startIndex, StringComparison.Ordinal)) >= 0)
        {
            count++;
            startIndex += value.Length;
        }

        return count;
    }
}
