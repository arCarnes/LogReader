namespace LogReader.App.ViewModels;

using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using LogReader.App.Models;
using LogReader.App.Services;
using LogReader.Core;
using LogReader.Core.Models;

public partial class MainViewModel
{
    private long _dashboardMemberSelectionRevision;

    [RelayCommand]
    private async Task CreateGroup()
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteRecoverableCommandAsync(() => _dashboardWorkspace.CreateGroupAsync(LogGroupKind.Dashboard));
    }

    [RelayCommand]
    private async Task CreateContainerGroup()
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteRecoverableCommandAsync(() => _dashboardWorkspace.CreateGroupAsync(LogGroupKind.Branch));
    }

    [RelayCommand]
    private Task CreateChildFolder(LogGroupViewModel? parent)
    {
        if (parent == null || ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        return RunViewActionAsync(() => CreateChildGroupAsync(parent, LogGroupKind.Branch));
    }

    [RelayCommand]
    private Task CreateChildDashboard(LogGroupViewModel? parent)
    {
        if (parent == null || ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        return RunViewActionAsync(() => CreateChildGroupAsync(parent, LogGroupKind.Dashboard));
    }

    [RelayCommand]
    private Task OpenDashboardGroup(LogGroupViewModel? group)
    {
        if (group == null)
            return Task.CompletedTask;

        return HandleDashboardGroupInvokedAsync(group);
    }

    public async Task<bool> CreateChildGroupAsync(LogGroupViewModel parent, LogGroupKind kind = LogGroupKind.Dashboard)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return false;

        var result = await ExecuteRecoverableCommandAsync(
            () => _dashboardWorkspace.CreateChildGroupAsync(parent, kind),
            false);
        return result.Value;
    }

    [RelayCommand]
    private Task DeleteGroup(LogGroupViewModel? groupVm)
    {
        if (groupVm == null || ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        if (!ConfirmDeleteGroup(groupVm))
            return Task.CompletedTask;

        return RunViewActionAsync(() => DeleteGroupCoreAsync(groupVm));
    }

    private Task DeleteGroupCoreAsync(LogGroupViewModel? groupVm)
        => ShouldIgnoreLoadAffectingAction()
            ? Task.CompletedTask
            : ExecuteRecoverableCommandAsync(() => _dashboardWorkspace.DeleteGroupAsync(groupVm));

    private bool ConfirmDeleteGroup(LogGroupViewModel groupVm)
    {
        var descendants = EnumerateDescendants(groupVm).ToList();
        var nestedDashboardCount = descendants.Count(group => group.Kind == LogGroupKind.Dashboard);
        var nestedFolderCount = descendants.Count(group => group.Kind == LogGroupKind.Branch);
        var itemLabel = groupVm.Kind == LogGroupKind.Branch ? "folder" : "dashboard";
        var lines = new List<string>
        {
            $"Delete the {itemLabel} \"{groupVm.Name}\"?",
            string.Empty,
            "This removes it from the current dashboard view."
        };

        if (nestedDashboardCount > 0 || nestedFolderCount > 0)
        {
            lines.Add(BuildNestedDeleteImpactMessage(nestedDashboardCount, nestedFolderCount));
        }

        lines.Add("This does not delete any log files from disk.");

        var result = _messageBoxService.Show(
            string.Join(Environment.NewLine, lines),
            groupVm.Kind == LogGroupKind.Branch ? "Delete Folder?" : "Delete Dashboard?",
            MessageBoxButton.YesNo,
            MessageBoxImage.None);
        return result == MessageBoxResult.Yes;
    }

    private static IEnumerable<LogGroupViewModel> EnumerateDescendants(LogGroupViewModel groupVm)
    {
        foreach (var child in groupVm.Children)
        {
            yield return child;
            foreach (var descendant in EnumerateDescendants(child))
                yield return descendant;
        }
    }

    private static string BuildNestedDeleteImpactMessage(int nestedDashboardCount, int nestedFolderCount)
    {
        var parts = new List<string>();
        if (nestedDashboardCount > 0)
            parts.Add(FormatCount(nestedDashboardCount, "nested dashboard"));

        if (nestedFolderCount > 0)
            parts.Add(FormatCount(nestedFolderCount, "nested folder"));

        return $"It also removes {string.Join(" and ", parts)}.";
    }

    private static string FormatCount(int count, string singularLabel)
        => count == 1 ? $"1 {singularLabel}" : $"{count} {singularLabel}s";

    [RelayCommand]
    private async Task ExportView()
    {
        await TryExportCurrentViewAsync();
    }

    [RelayCommand]
    private async Task ImportView()
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        var result = _fileDialogService.ShowOpenFileDialog(CreateImportViewDialogRequest());
        if (result.Accepted && result.FileNames.Count > 0)
        {
            ImportedView? importedView;
            try
            {
                importedView = await _dashboardWorkspace.ImportViewAsync(result.FileNames[0]);
            }
            catch (InvalidDataException ex)
            {
                _messageBoxService.Show(
                    ex.Message,
                    "Import Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }
            catch (IOException ex)
            {
                _messageBoxService.Show(
                    $"Could not read the selected view file: {ex.Message}",
                    "Import Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            if (importedView == null)
                return;
            if (!ConfirmImportPathTrust(importedView.Export))
            {
                _dashboardWorkspace.DiscardImportedView(importedView);
                return;
            }
            if (!await ConfirmImportViewReplacementAsync())
            {
                _dashboardWorkspace.DiscardImportedView(importedView);
                return;
            }

            await ApplyImportedViewWithScopeCleanupAsync(() => _dashboardWorkspace.ApplyImportedViewAsync(importedView));
        }
    }

    private async Task<bool> TryExportCurrentViewAsync()
    {
        var result = _fileDialogService.ShowSaveFileDialog(CreateExportViewDialogRequest());
        if (!result.Accepted || string.IsNullOrWhiteSpace(result.FileName))
            return false;

        var exportResult = await ExecuteRecoverableCommandAsync(
            async () =>
            {
                await _dashboardWorkspace.ExportViewAsync(result.FileName);
                return true;
            },
            false);
        return exportResult.Value;
    }

    private async Task<bool> ConfirmImportViewReplacementAsync()
    {
        if (Groups.Count == 0)
            return true;

        var result = _messageBoxService.Show(
            "Importing a view will replace your current dashboard view. Do you want to export it first?",
            "Export Current View?",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);

        return result switch
        {
            MessageBoxResult.Yes => await TryExportCurrentViewAsync(),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private bool ConfirmImportPathTrust(ViewExport export)
    {
        var assessment = ImportedViewPathTrustAnalyzer.Assess(export);
        if (!assessment.RequiresConfirmation)
            return true;

        var result = _messageBoxService.Show(
            BuildImportPathTrustWarningMessage(assessment),
            "Import Non-Local Paths?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        return result == MessageBoxResult.Yes;
    }

    private static string BuildImportPathTrustWarningMessage(ImportedViewPathTrustAssessment assessment)
    {
        var pathLabel = assessment.SuspiciousPathCount == 1 ? "file path" : "file paths";
        var lines = new List<string>
        {
            $"The imported dashboard view contains {assessment.SuspiciousPathCount} {pathLabel} that are not normal local drive-qualified Windows paths.",
            string.Empty,
            "Opening dashboards from this import can trigger network or other non-local file-system access."
        };

        if (assessment.SamplePaths.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Examples:");
            foreach (var path in assessment.SamplePaths)
                lines.Add($"- {path}");

            var remainingCount = assessment.SuspiciousPathCount - assessment.SamplePaths.Count;
            if (remainingCount > 0)
                lines.Add($"...and {remainingCount} more.");
        }

        lines.Add(string.Empty);
        lines.Add("Do you want to import this view anyway?");
        return string.Join(Environment.NewLine, lines);
    }

    private SaveFileDialogRequest CreateExportViewDialogRequest()
    {
        return new SaveFileDialogRequest(
            "Export View",
            "WeezTail View (*.json)|*.json",
            ".json",
            AddExtension: true,
            InitialDirectory: GetViewsDirectory(),
            FileName: CreateDefaultViewExportFileName());
    }

    private OpenFileDialogRequest CreateImportViewDialogRequest()
    {
        return new OpenFileDialogRequest(
            "Import View",
            "WeezTail View (*.json)|*.json",
            InitialDirectory: GetViewsDirectory());
    }

    private static string GetViewsDirectory() => AppPaths.EnsureDirectory(AppPaths.ViewsDirectory);

    private static string CreateDefaultViewExportFileName() => $"weeztail-view-{DateTime.Now:yyyy-MM-dd-HHmmss}.json";

    internal async Task ApplyImportedViewAsync(ViewExport export)
    {
        await ApplyImportedViewWithScopeCleanupAsync(() => _dashboardWorkspace.ApplyImportedViewAsync(export));
    }

    internal async Task ApplyImportedViewAsync(ImportedView importedView)
    {
        await ApplyImportedViewWithScopeCleanupAsync(() => _dashboardWorkspace.ApplyImportedViewAsync(importedView));
    }

    private async Task ApplyImportedViewWithScopeCleanupAsync(Func<Task> applyImportAsync)
    {
        var previousDashboardScopeIds = CaptureDashboardScopeIds();
        if (!await ExecuteRecoverableCommandAsync(applyImportAsync))
            return;

        ClearDashboardMemberBatchSelection();
        await FlushPreviousDashboardScopesAfterImportAsync(previousDashboardScopeIds);
    }

    private IReadOnlyList<string> CaptureDashboardScopeIds()
    {
        return Groups
            .Where(group => group.Kind == LogGroupKind.Dashboard)
            .Select(group => group.Id)
            .Concat(Tabs
                .Where(tab => !tab.IsAdHocScope)
                .Select(tab => tab.ScopeDashboardId))
            .Where(scopeDashboardId => !string.IsNullOrEmpty(scopeDashboardId))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToList();
    }

    private async Task FlushPreviousDashboardScopesAfterImportAsync(IReadOnlyList<string> previousDashboardScopeIds)
    {
        if (previousDashboardScopeIds.Count == 0)
            return;

        BeginTabCollectionNotificationSuppression();
        try
        {
            foreach (var dashboardId in previousDashboardScopeIds)
            {
                var scopeKey = WorkspaceScopeKey.FromDashboardId(dashboardId);
                await _tabWorkspace.FlushScopeTabsAsync(dashboardId);
                SearchPanel.ResetScopeState(scopeKey);
                FilterPanel.ResetScopeState(scopeKey);
            }

            NotifyFilteredTabsChanged();
        }
        finally
        {
            await EndTabCollectionNotificationSuppressionAsync();
        }
    }

    [RelayCommand]
    private Task AddDashboardFiles(LogGroupViewModel? groupVm)
    {
        if (groupVm == null || ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        return RunViewActionAsync(() => AddFilesToDashboardAsync(groupVm));
    }

    public async Task AddFilesToDashboardAsync(LogGroupViewModel groupVm)
    {
        if (!groupVm.CanManageFiles || ShouldIgnoreLoadAffectingAction())
            return;

        var result = _fileDialogService.ShowOpenFileDialog(
            new OpenFileDialogRequest(
                "Add Files to Dashboard",
                "Log Files (*.log;*.txt)|*.log;*.txt|All Files (*.*)|*.*",
                Multiselect: true,
                InitialDirectory: GetDefaultOpenDirectory()));

        if (!result.Accepted || result.FileNames.Count == 0)
            return;

        await ExecuteDashboardMemberMutationAsync(() =>
            _dashboardWorkspace.AddFilesToDashboardAsync(groupVm, result.FileNames));
        if (result.FileNames.Count == 1 &&
            _settings.DateRollingPatterns?.Any(rule => !string.IsNullOrEmpty(rule.DailyFilenameDateFormat)) == true)
        {
            var entries = await _fileCatalogService.GetByPathsAsync(result.FileNames);
            if (entries.TryGetValue(result.FileNames[0], out var entry) && groupVm.Model.FileIds.Contains(entry.Id) &&
                entry.DailyFilename == null)
                await OfferDailyFilenameAsync(entry, showNoMatch: false);
        }
    }

    [RelayCommand]
    private Task BulkAddDashboardFiles(LogGroupViewModel? groupVm)
    {
        if (groupVm == null || ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        return RunViewActionAsync(() => BulkAddFilesToDashboardAsync(groupVm));
    }

    public async Task BulkAddFilesToDashboardAsync(LogGroupViewModel groupVm)
    {
        if (!groupVm.CanManageFiles || ShouldIgnoreLoadAffectingAction())
            return;

        var result = _bulkOpenPathsDialogService.ShowDialog(
            new BulkOpenPathsDialogRequest(BulkOpenPathsScope.Dashboard, groupVm.Name));
        if (!result.Accepted)
            return;

        var filePaths = BulkFilePathHelper.Parse(result.PathsText);
        if (filePaths.Count == 0)
            return;

        await ExecuteDashboardMemberMutationAsync(() =>
            _dashboardWorkspace.AddFilesToDashboardAsync(groupVm, filePaths));
    }

    [RelayCommand]
    private async Task BulkOpenAdHocFiles()
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        var result = _bulkOpenPathsDialogService.ShowDialog(
            new BulkOpenPathsDialogRequest(BulkOpenPathsScope.AdHoc));
        if (!result.Accepted)
            return;

        var filePaths = BulkFilePathHelper.Parse(result.PathsText);
        if (filePaths.Count == 0)
            return;

        await OpenFilePathsAsync(filePaths);
    }

    [RelayCommand]
    private async Task BulkAddFilesToActiveDashboard()
    {
        var activeDashboard = GetActiveDashboard();
        if (activeDashboard == null)
            return;

        await BulkAddFilesToDashboardAsync(activeDashboard);
    }

    public async Task RemoveFileFromDashboardAsync(LogGroupViewModel groupVm, string fileId)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteDashboardMemberMutationAsync(() =>
            _dashboardWorkspace.RemoveFileFromDashboardAsync(groupVm, fileId));
    }

    public async Task RemoveFilesFromDashboardAsync(LogGroupViewModel groupVm, IReadOnlyList<string> fileIds)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteDashboardMemberMutationAsync(() =>
            _dashboardWorkspace.RemoveFilesFromDashboardAsync(groupVm, fileIds));
    }

    [RelayCommand]
    private Task DuplicateDashboardGroup(LogGroupViewModel? group)
    {
        if (group == null || ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        return RunViewActionAsync(() => DuplicateGroupAsync(group));
    }

    public async Task DuplicateGroupAsync(LogGroupViewModel group)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteRecoverableCommandAsync(() => _dashboardWorkspace.DuplicateGroupAsync(group));
    }

    [RelayCommand]
    private Task CopyDashboardFilesToDashboard(LogGroupViewModel? group)
    {
        if (group == null || ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        return RunViewActionAsync(() => CopyDashboardFilesToDashboardAsync(group));
    }

    public async Task CopyDashboardFilesToDashboardAsync(LogGroupViewModel sourceGroup)
    {
        if (!sourceGroup.CanManageFiles || sourceGroup.Model.FileIds.Count == 0 || ShouldIgnoreLoadAffectingAction())
            return;

        var request = CreateDashboardTargetPickerRequest(
            "Copy Files To Dashboard",
            "Copy Files",
            sourceGroup.Model.FileIds,
            sourceGroup.Id);
        var result = _dashboardTargetPickerDialogService.ShowDialog(request);
        if (!result.Accepted || string.IsNullOrWhiteSpace(result.DashboardId))
            return;

        var targetGroup = Groups.FirstOrDefault(group => string.Equals(group.Id, result.DashboardId, StringComparison.Ordinal));
        if (targetGroup == null)
            return;

        await ExecuteDashboardMemberMutationAsync(() =>
            _dashboardWorkspace.CopyFilesToDashboardAsync(targetGroup, sourceGroup.Model.FileIds));
    }

    internal Task CopyDashboardMemberFileToDashboardAsync(LogGroupViewModel sourceGroup, GroupFileMemberViewModel fileVm)
        => RunViewActionAsync(() => CopyFileToDashboardAsync(fileVm.FileId, fileVm.FilePath, sourceGroup.Id, isAdHoc: false));

    internal Task CopyDashboardMemberFilesToDashboardAsync(
        LogGroupViewModel sourceGroup,
        IReadOnlyList<GroupFileMemberViewModel> fileVms)
        => RunViewActionAsync(() => CopyFilesToDashboardAsync(sourceGroup, fileVms.Select(fileVm => fileVm.FileId).ToList()));

    internal Task CopyAdHocMemberFileToDashboardAsync(GroupFileMemberViewModel fileVm)
        => RunViewActionAsync(() => CopyFileToDashboardAsync(fileVm.FileId, fileVm.FilePath, sourceDashboardId: null, isAdHoc: true));

    private async Task CopyFileToDashboardAsync(string fileId, string filePath, string? sourceDashboardId, bool isAdHoc)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        var request = CreateDashboardTargetPickerRequest(
            "Copy to Dashboard",
            "Copy",
            new[] { fileId },
            sourceDashboardId);
        var result = _dashboardTargetPickerDialogService.ShowDialog(request);
        if (!result.Accepted || string.IsNullOrWhiteSpace(result.DashboardId))
            return;

        var targetGroup = Groups.FirstOrDefault(group => string.Equals(group.Id, result.DashboardId, StringComparison.Ordinal));
        if (targetGroup == null)
            return;

        await ExecuteDashboardMemberMutationAsync(() => isAdHoc
            ? _dashboardWorkspace.CopyFilePathToDashboardAsync(targetGroup, filePath)
            : _dashboardWorkspace.CopyFileToDashboardAsync(targetGroup, fileId));
    }

    private async Task CopyFilesToDashboardAsync(LogGroupViewModel sourceGroup, IReadOnlyList<string> fileIds)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        var request = CreateDashboardTargetPickerRequest(
            "Copy to Dashboard",
            "Copy",
            fileIds,
            sourceGroup.Id);
        var result = _dashboardTargetPickerDialogService.ShowDialog(request);
        if (!result.Accepted || string.IsNullOrWhiteSpace(result.DashboardId))
            return;

        var targetGroup = Groups.FirstOrDefault(group => string.Equals(group.Id, result.DashboardId, StringComparison.Ordinal));
        if (targetGroup == null)
            return;

        await ExecuteDashboardMemberMutationAsync(() =>
            _dashboardWorkspace.CopyFilesToDashboardAsync(targetGroup, fileIds));
    }

    internal DashboardTargetPickerRequest CreateDashboardTargetPickerRequest(
        string title,
        string confirmText,
        IReadOnlyList<string> fileIds,
        string? sourceDashboardId)
    {
        var distinctFileIds = fileIds
            .Where(fileId => !string.IsNullOrWhiteSpace(fileId))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var rows = Groups
            .Where(group => group.CanManageFiles)
            .Select(group => CreateDashboardTargetPickerRow(group, distinctFileIds, sourceDashboardId))
            .ToList();

        return new DashboardTargetPickerRequest(title, confirmText, rows);
    }

    private DashboardTargetPickerRow CreateDashboardTargetPickerRow(
        LogGroupViewModel group,
        IReadOnlyList<string> fileIds,
        string? sourceDashboardId)
    {
        var existingCount = fileIds.Count(fileId => group.Model.FileIds.Contains(fileId));
        var newCount = fileIds.Count - existingCount;
        var isSource = !string.IsNullOrWhiteSpace(sourceDashboardId) &&
                       string.Equals(group.Id, sourceDashboardId, StringComparison.Ordinal);
        var isEnabled = !isSource && newCount > 0;
        var statusText = fileIds.Count <= 1
            ? existingCount > 0 ? "Already contains file" : string.Empty
            : newCount == 0 ? "Already contains all files" : $"{newCount} new, {existingCount} already present";

        return new DashboardTargetPickerRow(
            group.Id,
            group.Name,
            BuildDashboardPath(group),
            isEnabled,
            statusText);
    }

    private static string BuildDashboardPath(LogGroupViewModel group)
    {
        var parents = new Stack<string>();
        var current = group.Parent;
        while (current != null)
        {
            parents.Push(current.Name);
            current = current.Parent;
        }

        return parents.Count == 0
            ? "Top level"
            : string.Join(" / ", parents);
    }

    public async Task ReorderDashboardFileAsync(
        LogGroupViewModel groupVm,
        string draggedFileId,
        string targetFileId,
        DropPlacement placement)
        => await ReorderDashboardFilesAsync(groupVm, new[] { draggedFileId }, targetFileId, placement);

    public async Task ReorderDashboardFilesAsync(
        LogGroupViewModel groupVm,
        IReadOnlyList<string> draggedFileIds,
        string targetFileId,
        DropPlacement placement)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteDashboardMemberMutationAsync(() =>
            _dashboardWorkspace.ReorderFilesInDashboardAsync(groupVm, draggedFileIds, targetFileId, placement));
    }

    public async Task MoveDashboardFileAsync(
        LogGroupViewModel sourceGroupVm,
        LogGroupViewModel targetGroupVm,
        string draggedFileId,
        string? targetFileId,
        DropPlacement placement)
        => await MoveDashboardFilesAsync(sourceGroupVm, targetGroupVm, new[] { draggedFileId }, targetFileId, placement);

    public async Task MoveDashboardFilesAsync(
        LogGroupViewModel sourceGroupVm,
        LogGroupViewModel targetGroupVm,
        IReadOnlyList<string> draggedFileIds,
        string? targetFileId,
        DropPlacement placement)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteDashboardMemberMutationAsync(() =>
            _dashboardWorkspace.MoveFilesBetweenDashboardsAsync(
                sourceGroupVm,
                targetGroupVm,
                draggedFileIds,
                targetFileId,
                placement));
    }

    [RelayCommand]
    private Task MoveDashboardGroupUp(LogGroupViewModel? group)
    {
        if (group == null || ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        return RunViewActionAsync(() => MoveGroupUpAsync(group));
    }

    public async Task MoveGroupUpAsync(LogGroupViewModel group)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteRecoverableCommandAsync(() => _dashboardWorkspace.MoveGroupUpAsync(group));
    }

    [RelayCommand]
    private Task MoveDashboardGroupDown(LogGroupViewModel? group)
    {
        if (group == null || ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        return RunViewActionAsync(() => MoveGroupDownAsync(group));
    }

    public async Task MoveGroupDownAsync(LogGroupViewModel group)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteRecoverableCommandAsync(() => _dashboardWorkspace.MoveGroupDownAsync(group));
    }

    public bool CanMoveGroupTo(LogGroupViewModel source, LogGroupViewModel target, DropPlacement placement)
        => _dashboardWorkspace.CanMoveGroupTo(source, target, placement);

    public async Task MoveGroupToAsync(LogGroupViewModel source, LogGroupViewModel target, DropPlacement placement)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        await ExecuteRecoverableCommandAsync(() => _dashboardWorkspace.MoveGroupToAsync(source, target, placement));
    }

    internal Task HandleDashboardGroupInvokedAsync(LogGroupViewModel group)
    {
        if (!AreDashboardNavigationActionsEnabled)
            return Task.CompletedTask;

        return RunViewActionAsync(async () =>
        {
            if (group.Kind == LogGroupKind.Dashboard)
            {
                var wasActiveDashboard = string.Equals(ActiveDashboardId, group.Id, StringComparison.Ordinal);
                if (!wasActiveDashboard)
                    ToggleGroupSelection(group);

                await OpenGroupFilesAsync(group);
                return;
            }

            ToggleGroupSelection(group);
        });
    }

    internal Task SetDashboardMemberDisplayNameAsync(GroupFileMemberViewModel member, string? name)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return Task.CompletedTask;

        return _dashboardWorkspace.SetFileDisplayNameAsync(member.FileId, name);
    }

    internal void BeginDashboardTreeRename(LogGroupViewModel? group)
    {
        if (group == null || group.IsEditing || ShouldIgnoreLoadAffectingAction())
            return;

        group.BeginEdit();
    }

    internal async Task CommitDashboardTreeRenameAsync(LogGroupViewModel group)
    {
        if (!group.IsEditing || ShouldIgnoreLoadAffectingAction())
            return;

        if (_isDashboardTreeRenameCommitPending && ReferenceEquals(_pendingDashboardTreeRenameGroup, group))
            return;

        _isDashboardTreeRenameCommitPending = true;
        _pendingDashboardTreeRenameGroup = group;
        try
        {
            await RunViewActionAsync(() => group.CommitEditAsync());
        }
        finally
        {
            if (ReferenceEquals(_pendingDashboardTreeRenameGroup, group))
            {
                _pendingDashboardTreeRenameGroup = null;
                _isDashboardTreeRenameCommitPending = false;
            }
        }
    }

    internal void CancelDashboardTreeRename(LogGroupViewModel group)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        group.CancelEdit();
    }

    internal Task ApplyDashboardTreeModifierAsync(
        LogGroupViewModel? group,
        int daysBack,
        IReadOnlyList<ReplacementPattern> patterns,
        bool isAdHoc)
    {
        if (IsShuttingDown || (isAdHoc && IsLoadAffectingActionFrozen))
            return Task.CompletedTask;

        return RunViewActionAsync(async () =>
        {
            if (isAdHoc)
                await ApplyAdHocModifierAsync(daysBack, patterns);
            else if (group != null)
                await ApplyDashboardModifierAsync(group, daysBack, patterns);
        });
    }

    internal Task ClearDashboardTreeModifierAsync(LogGroupViewModel? group, bool isAdHoc)
    {
        if (IsShuttingDown || (isAdHoc && IsLoadAffectingActionFrozen))
            return Task.CompletedTask;

        return RunViewActionAsync(async () =>
        {
            if (isAdHoc)
                await ClearAdHocModifierAsync();
            else if (group != null)
                await ClearDashboardModifierAsync(group);
        });
    }

    internal Task OpenDashboardMemberFileAsync(LogGroupViewModel groupVm, GroupFileMemberViewModel fileVm)
    {
        if (!AreDashboardNavigationActionsEnabled)
            return Task.CompletedTask;

        return RunViewActionAsync(async () =>
        {
            if (groupVm.Kind != LogGroupKind.Dashboard)
            {
                await OpenFilePathAsync(fileVm.FilePath);
                return;
            }

            var fileId = fileVm.FileId;
            var selectionRevision = ++_dashboardMemberSelectionRevision;
            Task? load = null;
            if (ActiveDashboardId != groupVm.Id)
            {
                ToggleGroupSelection(groupVm);
                var anchorMember = groupVm.MemberFiles.FirstOrDefault(member =>
                    string.Equals(member.FileId, fileVm.FileId, StringComparison.Ordinal));
                if (anchorMember != null)
                    groupVm.SetBatchMemberSelectionAnchor(anchorMember);
                load = RunViewActionAsync(() => OpenGroupFilesAsync(groupVm, fileId));
            }
            var navigationRevision = _scopeNavigationRevision;
            if (!await RefreshDailyFilenamesForNavigationAsync(groupVm))
                return;
            while (IsCurrentNavigation() && CurrentPath() is { } path)
            {
                if (FindTabInScope(path, groupVm.Id) == null)
                {
                    _dashboardActivation.PrioritizeDashboardMember(groupVm, fileId);
                    var pendingLoad = _dashboardActivation.TryGetInteractiveDashboardLoadTask(groupVm.Id, out var currentLoad)
                        ? currentLoad : load;
                    if (pendingLoad != null)
                        await WaitForDashboardMemberPlaceholderAsync(groupVm, path, pendingLoad);
                    else
                    {
                        await _dashboardActivation.WaitForMemberOpenPermissionAsync(groupVm.Id, path, CancellationToken.None);
                        if (!IsCurrentNavigation() || CurrentPath() is not { } permittedPath)
                            return;
                        if (!SamePath(path, permittedPath))
                            continue;
                        await OpenFilePathInScopeAsync(path, groupVm.Id,
                            reloadIfLoadError: true, activateTab: false);
                    }
                }

                if (!await RefreshDailyFilenamesForNavigationAsync(groupVm))
                    return;
                if (CurrentPath() is { } currentPath && !SamePath(path, currentPath))
                {
                    load = null;
                    continue;
                }

                if (IsCurrentNavigation() && CurrentPath() != null && FindTabInScope(path, groupVm.Id) is { } tab)
                    SelectedTab = tab;
                return;
            }

            string? CurrentPath() => groupVm.MemberFiles.FirstOrDefault(member =>
                member.FileId == fileId && !member.HasPathResolutionError)?.FilePath;

            bool IsCurrentNavigation() => selectionRevision == _dashboardMemberSelectionRevision &&
                navigationRevision == _scopeNavigationRevision && ActiveDashboardId == groupVm.Id &&
                !IsShuttingDown && Groups.Contains(groupVm);
        });
    }

    private bool CanTransitionDashboard(LogGroupViewModel? group)
        => !IsShuttingDown && group?.Kind == LogGroupKind.Dashboard && Groups.Contains(group);

    [RelayCommand(CanExecute = nameof(CanTransitionDashboard), AllowConcurrentExecutions = true)]
    internal Task ReloadDashboardAsync(LogGroupViewModel groupVm)
    {
        return RunDashboardRowActionAsync(groupVm, "Reloading dashboard…", async () =>
        {
            var revision = await _dashboardActivation.RunDashboardTransitionAsync(groupVm.Id,
                () => BeginDashboardReloadAsync(groupVm.Id));
            if (!_dashboardActivation.IsCurrentDashboardTransition(groupVm.Id, revision))
                return;
            var replacement = Groups.FirstOrDefault(group => group.Id == groupVm.Id);
            if (replacement != null)
                await OpenGroupFilesAsync(replacement);
        });
    }

    [RelayCommand(CanExecute = nameof(CanTransitionDashboard), AllowConcurrentExecutions = true)]
    public Task UnloadDashboardAsync(LogGroupViewModel groupVm)
    {
        return RunDashboardRowActionAsync(groupVm, "Unloading dashboard…", async () =>
        {
            var dashboardId = groupVm.Id;
            var scopeKey = WorkspaceScopeKey.FromDashboardId(dashboardId);

            await _dashboardActivation.RunDashboardTransitionAsync(dashboardId, FlushScopeAsync);

            async Task FlushScopeAsync()
            {
                BeginTabCollectionNotificationSuppression();
                try
                {
                    await _tabWorkspace.FlushScopeTabsAsync(dashboardId);
                    groupVm.SetLoadProgress(new DashboardLoadProgress(groupVm.LoadProgress.Revision, DashboardLoadPhase.Idle, 0, 0, 0, 0));
                    SearchPanel.ResetScopeState(scopeKey);
                    FilterPanel.ResetScopeState(scopeKey);
                    NotifyFilteredTabsChanged();
                }
                finally
                {
                    await EndTabCollectionNotificationSuppressionAsync();
                }

                if (string.Equals(ActiveDashboardId, dashboardId, StringComparison.Ordinal))
                    ActivateAdHocScopeCore();
            }
        });
    }

    private Task RunDashboardRowActionAsync(LogGroupViewModel group, string status, Func<Task> action)
    {
        if (!CanTransitionDashboard(group))
            return Task.CompletedTask;

        return RunViewActionAsync(async () =>
        {
            var revision = ++group.TransitionStatusRevision;
            using var loadingLease = BeginWorkspaceLoading(status);
            group.TransitionStatus = status;
            UpdateCloseTabReadiness(group);
            NotifyDashboardLoadStateChanged();
            try { await action(); }
            finally
            {
                if (group.TransitionStatusRevision == revision)
                {
                    group.TransitionStatus = string.Empty;
                    UpdateCloseTabReadiness(group);
                    NotifyDashboardLoadStateChanged();
                }
            }
        });
    }

    private void UpdateCloseTabReadiness(LogGroupViewModel group)
    {
        foreach (var tab in Tabs.Where(tab => tab.ScopeDashboardId == group.Id))
            tab.CloseWaitReason = group.TransitionStatus;
        CloseTabCommand.NotifyCanExecuteChanged();
    }

    private async Task BeginDashboardReloadAsync(string dashboardId)
    {
        var scopeKey = WorkspaceScopeKey.FromDashboardId(dashboardId);
        var capturedRecentStates = _tabWorkspace.CaptureScopeTabStates(
            dashboardId,
            preserveFilterSnapshots: false);

        var storedGroups = (await _groupRepo.GetAllAsync()).ToDictionary(group => group.Id, StringComparer.Ordinal);
        if (IsShuttingDown)
            return;
        var refreshedGroups = Groups.ToDictionary(group => group.Id, group => group.Model, StringComparer.Ordinal);
        if (storedGroups.TryGetValue(dashboardId, out var storedGroup))
        {
            for (var current = storedGroup; ;)
            {
                refreshedGroups[current.Id] = current;
                if (current.ParentGroupId == null || !storedGroups.TryGetValue(current.ParentGroupId, out current))
                    break;
            }
        }
        else
            refreshedGroups.Remove(dashboardId);
        _dashboardWorkspace.ReconcileGroupsCollection(refreshedGroups.Values.ToList());
        await _dashboardActivation.PrepareDashboardReloadAsync(dashboardId);
        var refreshedGroup = Groups.FirstOrDefault(group =>
            group.Kind == LogGroupKind.Dashboard &&
            string.Equals(group.Id, dashboardId, StringComparison.Ordinal));
        BeginTabCollectionNotificationSuppression();
        try
        {
            await _tabWorkspace.FlushScopeTabsAsync(dashboardId);
            if (ActiveDashboardId == dashboardId)
                ClearDashboardMemberBatchSelection();
            SearchPanel.ResetScopeState(scopeKey);
            FilterPanel.ResetScopeState(scopeKey);
            _tabWorkspace.SeedRecentTabStatesForScope(
                dashboardId,
                capturedRecentStates,
                refreshedGroup?.MemberFiles.Select(member => member.FilePath) ?? Array.Empty<string>());
            NotifyFilteredTabsChanged();
        }
        finally
        {
            await EndTabCollectionNotificationSuppressionAsync();
        }
    }

    internal Task RemoveDashboardMemberFileAsync(LogGroupViewModel groupVm, GroupFileMemberViewModel fileVm)
        => RemoveDashboardMemberFilesAsync(groupVm, new[] { fileVm });

    internal Task RemoveDashboardMemberFilesAsync(
        LogGroupViewModel groupVm,
        IReadOnlyList<GroupFileMemberViewModel> fileVms)
    {
        if (fileVms.Count == 0 || !ConfirmRemoveDashboardMemberFiles(fileVms.Count))
            return Task.CompletedTask;

        return RunViewActionAsync(() => RemoveFilesFromDashboardAsync(
            groupVm,
            fileVms.Select(fileVm => fileVm.FileId).ToList()));
    }

    private bool ConfirmRemoveDashboardMemberFiles(int fileCount)
    {
        var result = _messageBoxService.Show(
            BuildRemoveDashboardMemberFilesConfirmationMessage(fileCount),
            "Remove from Dashboard",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        return result == MessageBoxResult.Yes;
    }

    internal static string BuildRemoveDashboardMemberFilesConfirmationMessage(int fileCount)
    {
        var fileWord = fileCount == 1 ? "file" : "files";
        return $"Remove {fileCount} {fileWord} from this dashboard?\n\nThe {fileWord} will remain on disk.";
    }

    internal void ClearDashboardMemberBatchSelection()
    {
        foreach (var group in Groups)
            group.ClearBatchSelectedMemberFiles();
    }

    private async Task ExecuteDashboardMemberMutationAsync(Func<Task<bool>> operation)
    {
        var result = await ExecuteRecoverableCommandAsync(operation, failureValue: false);
        if (result.Succeeded && result.Value)
            ClearDashboardMemberBatchSelection();
    }

    internal void PrepareDashboardMemberNormalSelection(LogGroupViewModel groupVm, GroupFileMemberViewModel fileVm)
    {
        ClearDashboardMemberBatchSelectionExcept(groupVm);
        groupVm.ClearBatchSelectedMemberFiles();
        groupVm.SetBatchMemberSelectionAnchor(fileVm);
    }

    internal void ApplyDashboardMemberBatchSelection(
        LogGroupViewModel groupVm,
        GroupFileMemberViewModel fileVm,
        bool isShiftSelection,
        bool isToggleSelection)
    {
        ClearDashboardMemberBatchSelectionExcept(groupVm);

        if (isShiftSelection)
        {
            groupVm.SelectBatchMemberFileRange(fileVm);
            return;
        }

        if (isToggleSelection)
        {
            groupVm.ToggleBatchMemberFile(fileVm);
            return;
        }

        groupVm.SelectOnlyBatchMemberFile(fileVm);
    }

    internal void PrepareDashboardMemberContextSelection(LogGroupViewModel groupVm, GroupFileMemberViewModel fileVm)
    {
        ClearDashboardMemberBatchSelectionExcept(groupVm);
        if (!fileVm.IsBatchSelected)
            groupVm.SelectOnlyBatchMemberFile(fileVm);
    }

    internal IReadOnlyList<GroupFileMemberViewModel> ResolveDashboardMemberActionTargets(
        LogGroupViewModel groupVm,
        GroupFileMemberViewModel fileVm)
    {
        var selected = groupVm.GetBatchSelectedMemberFiles();
        return selected.Any(member => ReferenceEquals(member, fileVm))
            ? selected
            : new[] { fileVm };
    }

    internal IReadOnlyList<string> PrepareDashboardMemberDragFileIds(
        LogGroupViewModel groupVm,
        GroupFileMemberViewModel fileVm)
    {
        ClearDashboardMemberBatchSelectionExcept(groupVm);

        var selected = groupVm.GetBatchSelectedMemberFiles();
        if (fileVm.IsBatchSelected && selected.Count > 0)
            return selected.Select(member => member.FileId).ToList();

        groupVm.ClearBatchSelectedMemberFiles();
        return new[] { fileVm.FileId };
    }

    private void ClearDashboardMemberBatchSelectionExcept(LogGroupViewModel groupVm)
    {
        foreach (var group in Groups)
        {
            if (!ReferenceEquals(group, groupVm))
                group.ClearBatchSelectedMemberFiles();
        }
    }

    internal bool CanDropDashboardFilesOnFile(
        LogGroupViewModel sourceGroupVm,
        LogGroupViewModel targetGroupVm,
        IReadOnlyList<string> draggedFileIds,
        string targetFileId,
        DropPlacement placement)
    {
        return _dashboardWorkspace.CanDropDashboardFilesOnFile(
            sourceGroupVm,
            targetGroupVm,
            draggedFileIds,
            targetFileId,
            placement);
    }

    internal bool CanDropDashboardFilesOnGroup(
        LogGroupViewModel sourceGroupVm,
        LogGroupViewModel targetGroupVm,
        IReadOnlyList<string> draggedFileIds)
    {
        return _dashboardWorkspace.CanDropDashboardFilesOnGroup(
            sourceGroupVm,
            targetGroupVm,
            draggedFileIds);
    }

    internal async Task<bool> ApplyDashboardFilesDropAsync(
        LogGroupViewModel sourceGroupVm,
        LogGroupViewModel targetGroupVm,
        IReadOnlyList<string> draggedFileIds,
        string? targetFileId,
        DropPlacement placement)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return false;

        var result = await ExecuteRecoverableCommandAsync(
            () => _dashboardWorkspace.ApplyDashboardFilesDropAsync(
                sourceGroupVm,
                targetGroupVm,
                draggedFileIds,
                targetFileId,
                placement),
            failureValue: false);
        var changed = result.Succeeded && result.Value;
        if (changed)
            ClearDashboardMemberBatchSelection();

        return changed;
    }

    public void ToggleGroupSelection(LogGroupViewModel group)
    {
        if (!AreDashboardNavigationActionsEnabled)
            return;

        var previousActiveDashboardId = ActiveDashboardId;
        var wasActive = string.Equals(previousActiveDashboardId, group.Id, StringComparison.Ordinal);
        ClearDashboardMemberBatchSelection();
        ClearGroupSelection();

        string? nextActiveDashboardId = null;
        if (group.Kind == LogGroupKind.Dashboard && !wasActive)
        {
            group.IsSelected = true;
            nextActiveDashboardId = group.Id;
        }

        ActiveDashboardId = nextActiveDashboardId;
        NotifyFilteredTabsChanged();
    }

    public Task OpenGroupFilesAsync(LogGroupViewModel group)
        => OpenGroupFilesAsync(group, requestedFileId: null);

    private async Task OpenGroupFilesAsync(LogGroupViewModel group, string? requestedFileId)
    {
        if (!AreDashboardNavigationActionsEnabled)
            return;

        await ExecuteRecoverableCommandAsync(async () =>
        {
            if (await RefreshDailyFilenamesForNavigationAsync(group) && !IsShuttingDown && Groups.Contains(group))
                await _dashboardActivation.OpenGroupFilesAsync(group, requestedFileId);
        });
    }

    public Task<IReadOnlyList<ReplacementPattern>> LoadReplacementPatternsAsync()
        => Task.FromResult<IReadOnlyList<ReplacementPattern>>(
            _settings.DateRollingPatterns);

    public bool HasDashboardModifier(LogGroupViewModel group)
        => _dashboardActivation.HasDashboardModifier(group.Id);

    public bool HasAdHocModifier()
        => _dashboardActivation.HasAdHocModifier();

    public async Task ApplyDashboardModifierAsync(LogGroupViewModel group, int daysBack, ReplacementPattern pattern)
        => await ApplyDashboardModifierAsync(group, daysBack, new[] { pattern });

    public async Task ApplyDashboardModifierAsync(LogGroupViewModel group, int daysBack, IReadOnlyList<ReplacementPattern> patterns)
    {
        if (IsShuttingDown || group.Kind != LogGroupKind.Dashboard || !Groups.Contains(group))
            return;

        SelectDashboard(group);
        ActiveDashboardId = group.Id;
        await ExecuteRecoverableCommandAsync(() =>
        {
            _dashboardActivation.SetDashboardModifier(group, daysBack, patterns);
            return QueueDailyFilenameRefresh(group, DailyFilenameDateProvider(), modifierChanged: true, openDashboard: true);
        });
    }

    public async Task ClearDashboardModifierAsync(LogGroupViewModel group)
    {
        if (IsShuttingDown || group.Kind != LogGroupKind.Dashboard || !Groups.Contains(group))
            return;

        var wasActiveScope = string.Equals(ActiveDashboardId, group.Id, StringComparison.Ordinal);
        ClearDashboardMemberBatchSelection();
        await ExecuteRecoverableCommandAsync(() =>
        {
            _dashboardActivation.ClearDashboardModifier(group);
            return QueueDailyFilenameRefresh(group, DailyFilenameDateProvider(), modifierChanged: true, openDashboard: wasActiveScope);
        });
    }

    public async Task ApplyAdHocModifierAsync(int daysBack, ReplacementPattern pattern)
        => await ApplyAdHocModifierAsync(daysBack, new[] { pattern });

    public async Task ApplyAdHocModifierAsync(int daysBack, IReadOnlyList<ReplacementPattern> patterns)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        ActivateAdHocScope();
        await ExecuteRecoverableCommandAsync(async () =>
        {
            await _dashboardActivation.SetAdHocModifierAsync(daysBack, patterns);
            ClearDashboardMemberBatchSelection();
            NotifyFilteredTabsChanged();
            if (_dashboardActivation.TryGetAdHocEffectivePaths(out var effectivePaths))
                await OpenPathsInCurrentScopeAsync(effectivePaths);
        });
    }

    public async Task ClearAdHocModifierAsync()
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        var basePaths = _dashboardActivation.GetAdHocBasePathsSnapshot();
        var wasAdHocScope = IsAdHocScopeActive;
        await ExecuteRecoverableCommandAsync(async () =>
        {
            await _dashboardActivation.ClearAdHocModifierAsync();
            ClearDashboardMemberBatchSelection();
            NotifyFilteredTabsChanged();
            if (wasAdHocScope)
                await OpenPathsInCurrentScopeAsync(basePaths);
        });
    }

    private LogGroupViewModel? GetActiveDashboard()
    {
        if (string.IsNullOrEmpty(ActiveDashboardId))
            return null;

        return Groups.FirstOrDefault(group =>
            string.Equals(group.Id, ActiveDashboardId, StringComparison.Ordinal) &&
            group.CanManageFiles);
    }
}
