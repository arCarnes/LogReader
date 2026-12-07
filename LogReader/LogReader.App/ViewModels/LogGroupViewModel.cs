namespace LogReader.App.ViewModels;

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using LogReader.App.Services;
using LogReader.Core.Models;

public partial class LogGroupViewModel : ObservableObject
{
    private const double TreeIndentStep = 15d;
    private const double MemberFileLabelOffset = 22d;
    private const double GuideRailOffset = 9d;
    private readonly Func<LogGroup, Task> _saveCallback;
    private int _erroredMemberFileCount;
    private HashSet<GroupFileMemberViewModel>? _memberFileSet;
    internal DashboardLoadProgress LoadProgress { get; private set; } = new(0, DashboardLoadPhase.Idle, 0, 0, 0, 0);

    internal void SetLoadProgress(DashboardLoadProgress progress)
    {
        LoadProgress = progress;
        IsDashboardLoading = progress.IsLoading;
        DashboardLoadStatus = progress.Status;
        OnPropertyChanged(nameof(RowLoadStatus));
    }

    internal long TransitionStatusRevision { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDashboardBusy))]
    [NotifyPropertyChangedFor(nameof(RowLoadStatus))]
    private string _transitionStatus = string.Empty;

    public bool IsDashboardBusy => IsDashboardLoading || TransitionStatus.Length != 0;
    public string RowLoadStatus => IsDashboardLoading ? DashboardLoadStatus : TransitionStatus.Length != 0 ? TransitionStatus
        : LoadProgress.Phase == DashboardLoadPhase.Idle ? string.Empty : DashboardLoadStatus;

    public LogGroup Model { get; }
    public string Id => Model.Id;

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private string _editName = string.Empty;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDashboardBusy))]
    private bool _isDashboardLoading;

    [ObservableProperty]
    private string _dashboardLoadStatus = string.Empty;

    [ObservableProperty]
    private long _dashboardReadyRevision;

    [ObservableProperty]
    private int _depth;

    [ObservableProperty]
    private bool _isFilterVisible = true;

    [ObservableProperty]
    private string _modifierLabel = string.Empty;

    public LogGroupViewModel? Parent { get; set; }
    public ObservableCollection<LogGroupViewModel> Children { get; } = new();

    public Thickness RowIndentMargin => new(Depth * TreeIndentStep, 0, 0, 0);
    public Thickness MemberFilesMargin => new((Depth * TreeIndentStep) + MemberFileLabelOffset, 0, 0, 4);
    public IReadOnlyList<Thickness> GuideRailMargins => Enumerable
        .Range(0, Depth)
        .Select(level => new Thickness((level * TreeIndentStep) + GuideRailOffset, 0, 0, 0))
        .ToArray();
    public LogGroupKind Kind => Model.Kind;
    public bool CanAddChild => Kind == LogGroupKind.Branch;
    public bool CanManageFiles => Kind == LogGroupKind.Dashboard;
    public string DisplayName => string.IsNullOrWhiteSpace(ModifierLabel)
        ? Name
        : $"{Name} [{ModifierLabel}]";
    public bool CanExpand => Kind == LogGroupKind.Branch
        ? Children.Count > 0
        : Model.FileIds.Count > 0 || MemberFiles.Count > 0;
    public int ErroredMemberFileCount => _erroredMemberFileCount;
    public bool HasErroredMemberFiles => _erroredMemberFileCount > 0;
    public string ErrorCountTag => $"({_erroredMemberFileCount})";

    public bool IsTreeVisible
    {
        get
        {
            if (!IsFilterVisible) return false;
            var current = Parent;
            while (current != null)
            {
                if (!current.IsExpanded) return false;
                current = current.Parent;
            }
            return true;
        }
    }

    public ObservableCollection<GroupFileMemberViewModel> MemberFiles { get; } = new BulkObservableCollection<GroupFileMemberViewModel>();
    public int BatchSelectedMemberFileCount => MemberFiles.Count(member => member?.IsBatchSelected == true);
    public bool HasBatchSelectedMemberFiles => BatchSelectedMemberFileCount > 0;

    private string? _batchSelectionAnchorFileId;

    public LogGroupViewModel(LogGroup model, Func<LogGroup, Task> saveCallback)
    {
        Model = model;
        _name = model.Name;
        _saveCallback = saveCallback;
        Children.CollectionChanged += OnStructureCollectionChanged;
        MemberFiles.CollectionChanged += OnStructureCollectionChanged;
    }

    partial void OnDepthChanged(int value)
    {
        OnPropertyChanged(nameof(RowIndentMargin));
        OnPropertyChanged(nameof(MemberFilesMargin));
        OnPropertyChanged(nameof(GuideRailMargins));
        OnPropertyChanged(nameof(CanAddChild));
    }

    partial void OnNameChanged(string value)
        => OnPropertyChanged(nameof(DisplayName));

    partial void OnIsExpandedChanged(bool value)
    {
        NotifyDescendantsTreeVisibility();
    }

    partial void OnIsFilterVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsTreeVisible));
    }

    partial void OnModifierLabelChanged(string value)
        => OnPropertyChanged(nameof(DisplayName));

    private void NotifyDescendantsTreeVisibility()
    {
        foreach (var child in Children)
        {
            child.OnPropertyChanged(nameof(IsTreeVisible));
            child.NotifyDescendantsTreeVisibility();
        }
    }

    public void AddChild(LogGroupViewModel child)
    {
        Children.Add(child);
        NotifyStructureChanged();
    }

    public void NotifyStructureChanged()
    {
        OnPropertyChanged(nameof(Kind));
        OnPropertyChanged(nameof(CanAddChild));
        OnPropertyChanged(nameof(CanManageFiles));
        OnPropertyChanged(nameof(CanExpand));
    }

    public void BeginEdit()
    {
        EditName = Name;
        IsEditing = true;
    }

    internal void NotifyTreeVisibilityChanged() => OnPropertyChanged(nameof(IsTreeVisible));

    internal static void ReconcileCollection<T>(ObservableCollection<T> collection, IReadOnlyList<T> desired) where T : class
    {
        var retained = desired.ToHashSet();
        for (var index = collection.Count - 1; index >= 0; index--)
            if (!retained.Contains(collection[index]))
                collection.RemoveAt(index);

        for (var index = 0; index < desired.Count; index++)
        {
            if (index < collection.Count && ReferenceEquals(collection[index], desired[index]))
                continue;
            var previousIndex = collection.IndexOf(desired[index]);
            if (previousIndex >= 0)
                collection.Move(previousIndex, index);
            else
                collection.Insert(index, desired[index]);
        }
    }

    internal void ReconcileMemberFiles(IEnumerable<GroupFileMemberViewModel> members)
    {
        var existing = MemberFiles.ToDictionary(member => member.FileId, StringComparer.Ordinal);
        var desired = members.Select(next =>
        {
            if (!existing.TryGetValue(next.FileId, out var current))
                return next;
            if (ReferenceEquals(current, next))
                return current;
            if (!string.Equals(current.FilePath, next.FilePath, StringComparison.OrdinalIgnoreCase) ||
                current.ShowFullPath != next.ShowFullPath)
            {
                next.IsBatchSelected = current.IsBatchSelected;
                return next;
            }
            current.ApplyPresentation(next);
            return current;
        }).ToList();
        ReconcileCollection(MemberFiles, desired);
        if (_batchSelectionAnchorFileId != null && !desired.Any(member => member.FileId == _batchSelectionAnchorFileId))
            _batchSelectionAnchorFileId = null;
        NotifyMemberStatusChanged();
    }

    internal bool ContainsMemberFile(GroupFileMemberViewModel member)
        => (_memberFileSet ??= MemberFiles.ToHashSet()).Contains(member);

    internal void ApplyMemberProbeError(GroupFileMemberViewModel member, string? error)
    {
        var members = _memberFileSet;
        var hadError = member.HasError;
        member.ErrorMessage = error;
        if (!ReferenceEquals(members, _memberFileSet))
            NotifyMemberStatusChanged();
        else if (hadError != member.HasError)
            UpdateErroredMemberFileCount(_erroredMemberFileCount + (member.HasError ? 1 : -1));
    }

    internal void NotifyMemberStatusChanged()
    {
        UpdateErroredMemberFileCount(MemberFiles.Count(member => member.HasError));
        NotifyBatchSelectionChanged();
    }

    public async Task CommitEditAsync()
    {
        if (string.IsNullOrWhiteSpace(EditName))
        {
            CancelEdit();
            return;
        }

        var nextName = EditName;
        var pendingModel = CloneModelWithName(nextName);
        await _saveCallback(pendingModel);

        Model.Name = nextName;
        Name = nextName;
        EditName = nextName;
        IsEditing = false;
    }

    public void CancelEdit()
    {
        IsEditing = false;
        EditName = Name;
    }

    public void RefreshMemberFiles(
        IEnumerable<LogTabViewModel> allTabs,
        IReadOnlyDictionary<string, string> fileIdToPath,
        IReadOnlyDictionary<string, bool> fileExistenceById,
        string? selectedFileId,
        bool showFullPath)
        => RefreshMemberFiles(
            BuildOpenTabsByFileId(allTabs),
            fileIdToPath,
            fileExistenceById,
            selectedFileId,
            showFullPath);

    public void RefreshMemberFiles(
        IReadOnlyDictionary<string, LogTabViewModel> openTabsByFileId,
        IReadOnlyDictionary<string, string> fileIdToPath,
        IReadOnlyDictionary<string, bool> fileExistenceById,
        string? selectedFileId,
        bool showFullPath)
        => RefreshMemberFiles(
            openTabsByFileId,
            fileIdToPath,
            ToProbeResults(fileExistenceById),
            selectedFileId,
            showFullPath);

    public void RefreshMemberFiles(
        IEnumerable<LogTabViewModel> allTabs,
        IReadOnlyDictionary<string, string> fileIdToPath,
        IReadOnlyDictionary<string, DashboardFileProbeResult> fileStatusById,
        string? selectedFileId,
        bool showFullPath)
        => RefreshMemberFiles(
            BuildOpenTabsByFileId(allTabs),
            fileIdToPath,
            fileStatusById,
            selectedFileId,
            showFullPath);

    public void RefreshMemberFiles(
        IReadOnlyDictionary<string, LogTabViewModel> openTabsByFileId,
        IReadOnlyDictionary<string, string> fileIdToPath,
        IReadOnlyDictionary<string, DashboardFileProbeResult> fileStatusById,
        string? selectedFileId,
        bool showFullPath)
        => RefreshMemberFilesPreserving(
            openTabsByFileId,
            fileIdToPath,
            fileStatusById,
            selectedFileId,
            showFullPath,
            preservedFileIds: null);

    internal void RefreshMemberFilesPreserving(
        IReadOnlyDictionary<string, LogTabViewModel> openTabsByFileId,
        IReadOnlyDictionary<string, string> fileIdToPath,
        IReadOnlyDictionary<string, DashboardFileProbeResult> fileStatusById,
        string? selectedFileId,
        bool showFullPath,
        IReadOnlySet<string>? preservedFileIds)
    {
        var existingMembersByFileId = preservedFileIds is { Count: > 0 }
            ? MemberFiles.ToDictionary(member => member.FileId, StringComparer.Ordinal)
            : null;
        var nextMembers = new List<GroupFileMemberViewModel>();
        foreach (var fileId in Model.FileIds)
        {
            if (preservedFileIds?.Contains(fileId) == true)
            {
                if (existingMembersByFileId!.TryGetValue(fileId, out var existingMember))
                    nextMembers.Add(existingMember);

                continue;
            }

            if (openTabsByFileId.TryGetValue(fileId, out var tab))
            {
                nextMembers.Add(new GroupFileMemberViewModel(
                    fileId,
                    tab.FileName,
                    tab.FilePath,
                    showFullPath,
                    isActiveDisplayed: string.Equals(fileId, selectedFileId, StringComparison.Ordinal),
                    fileSizeText: GroupFileMemberViewModel.CreateFileSizeText(tab),
                    customDisplayName: tab.CustomDisplayName));
            }
            else if (fileIdToPath.TryGetValue(fileId, out var path))
            {
                var fileName = Path.GetFileName(path);
                fileStatusById.TryGetValue(fileId, out var fileStatus);
                nextMembers.Add(new GroupFileMemberViewModel(
                    fileId,
                    fileName,
                    path,
                    showFullPath,
                    fileStatus.ErrorMessage,
                    isActiveDisplayed: string.Equals(fileId, selectedFileId, StringComparison.Ordinal)));
            }
        }

        ReconcileMemberFiles(nextMembers);
    }

    public void RefreshMemberFile(
        string fileId,
        LogTabViewModel? openTab,
        string? storedFilePath,
        bool fileExists,
        string? selectedFileId,
        bool showFullPath)
        => RefreshMemberFile(
            fileId,
            openTab,
            storedFilePath,
            fileExists ? DashboardFileProbeResult.Found : DashboardFileProbeResult.Missing,
            selectedFileId,
            showFullPath);

    public void RefreshMemberFile(
        string fileId,
        LogTabViewModel? openTab,
        string? storedFilePath,
        DashboardFileProbeResult fileStatus,
        string? selectedFileId,
        bool showFullPath)
    {
        var targetIndex = Model.FileIds.IndexOf(fileId);
        if (targetIndex < 0)
            return;

        var nextMember = CreateMemberFile(fileId, openTab, storedFilePath, fileStatus, selectedFileId, showFullPath);
        var existingIndex = FindMemberFileIndex(fileId);
        if (nextMember == null)
        {
            if (existingIndex >= 0)
                MemberFiles.RemoveAt(existingIndex);

            return;
        }

        if (existingIndex >= 0)
            nextMember.IsBatchSelected = MemberFiles[existingIndex].IsBatchSelected;

        if (existingIndex >= 0 &&
            string.Equals(MemberFiles[existingIndex].FilePath, nextMember.FilePath, StringComparison.OrdinalIgnoreCase) &&
            MemberFiles[existingIndex].ShowFullPath == nextMember.ShowFullPath)
        {
            var current = MemberFiles[existingIndex];
            current.ApplyPresentation(nextMember);
            if (existingIndex != targetIndex)
                MemberFiles.Move(existingIndex, Math.Min(targetIndex, MemberFiles.Count - 1));
            NotifyMemberStatusChanged();
            return;
        }

        if (existingIndex >= 0)
        {
            if (existingIndex == targetIndex)
            {
                MemberFiles[existingIndex] = nextMember;
                return;
            }

            MemberFiles.RemoveAt(existingIndex);
        }

        MemberFiles.Insert(Math.Min(targetIndex, MemberFiles.Count), nextMember);
    }

    public void SetActiveDisplayedMemberFile(string? selectedFileId)
    {
        foreach (var member in MemberFiles.ToArray())
            if (member != null)
                member.IsActiveDisplayed = string.Equals(member.FileId, selectedFileId, StringComparison.Ordinal);
    }

    public void SetActiveDisplayedMemberFilePath(string? selectedFilePath)
    {
        foreach (var member in MemberFiles.ToArray())
            if (member != null)
                member.IsActiveDisplayed = string.Equals(member.FilePath, selectedFilePath, StringComparison.OrdinalIgnoreCase);
    }

    public void ClearBatchSelectedMemberFiles()
    {
        var changed = false;
        foreach (var member in MemberFiles.ToArray())
        {
            if (!member.IsBatchSelected)
                continue;

            member.IsBatchSelected = false;
            changed = true;
        }

        if (_batchSelectionAnchorFileId != null)
        {
            _batchSelectionAnchorFileId = null;
            changed = true;
        }

        if (changed)
            NotifyBatchSelectionChanged();
    }

    public void SelectOnlyBatchMemberFile(GroupFileMemberViewModel fileVm)
    {
        var changed = false;
        foreach (var member in MemberFiles.ToArray())
        {
            var shouldSelect = ReferenceEquals(member, fileVm);
            if (member.IsBatchSelected == shouldSelect)
                continue;

            member.IsBatchSelected = shouldSelect;
            changed = true;
        }

        if (!string.Equals(_batchSelectionAnchorFileId, fileVm.FileId, StringComparison.Ordinal))
        {
            _batchSelectionAnchorFileId = fileVm.FileId;
            changed = true;
        }

        if (changed)
            NotifyBatchSelectionChanged();
    }

    public void ToggleBatchMemberFile(GroupFileMemberViewModel fileVm)
    {
        fileVm.IsBatchSelected = !fileVm.IsBatchSelected;
        _batchSelectionAnchorFileId = fileVm.FileId;
        NotifyBatchSelectionChanged();
    }

    public void SetBatchMemberSelectionAnchor(GroupFileMemberViewModel fileVm)
    {
        if (!MemberFiles.Contains(fileVm))
            return;

        _batchSelectionAnchorFileId = fileVm.FileId;
    }

    public void SelectBatchMemberFileRange(GroupFileMemberViewModel fileVm)
    {
        var targetIndex = MemberFiles.IndexOf(fileVm);
        if (targetIndex < 0)
            return;

        var anchorIndex = string.IsNullOrWhiteSpace(_batchSelectionAnchorFileId)
            ? -1
            : FindMemberFileIndex(_batchSelectionAnchorFileId);
        if (anchorIndex < 0)
        {
            SelectOnlyBatchMemberFile(fileVm);
            return;
        }

        var start = Math.Min(anchorIndex, targetIndex);
        var end = Math.Max(anchorIndex, targetIndex);
        var changed = false;
        for (var i = 0; i < MemberFiles.Count; i++)
        {
            var shouldSelect = i >= start && i <= end;
            if (MemberFiles[i].IsBatchSelected == shouldSelect)
                continue;

            MemberFiles[i].IsBatchSelected = shouldSelect;
            changed = true;
        }

        if (changed)
            NotifyBatchSelectionChanged();
    }

    public IReadOnlyList<GroupFileMemberViewModel> GetBatchSelectedMemberFiles()
        => MemberFiles.Where(member => member.IsBatchSelected).ToList();

    public void ReplaceMemberFiles(IEnumerable<GroupFileMemberViewModel> members)
    {
        var nextMembers = members as IList<GroupFileMemberViewModel> ?? members.ToList();
        var selectedFileIds = MemberFiles
            .Where(member => member?.IsBatchSelected == true)
            .Select(member => member.FileId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var member in nextMembers)
            member.IsBatchSelected = selectedFileIds.Contains(member.FileId);

        if (_batchSelectionAnchorFileId != null && !nextMembers.Any(member => string.Equals(member.FileId, _batchSelectionAnchorFileId, StringComparison.Ordinal)))
            _batchSelectionAnchorFileId = null;

        UpdateErroredMemberFileCount(nextMembers.Count(member => member.HasError));

        if (MemberFiles is BulkObservableCollection<GroupFileMemberViewModel> bulkMemberFiles)
        {
            bulkMemberFiles.ReplaceAll(nextMembers);
            NotifyBatchSelectionChanged();
            return;
        }

        MemberFiles.Clear();
        foreach (var member in nextMembers)
            MemberFiles.Add(member);

        NotifyBatchSelectionChanged();
    }

    private int FindMemberFileIndex(string fileId)
    {
        for (var i = 0; i < MemberFiles.Count; i++)
        {
            if (string.Equals(MemberFiles[i].FileId, fileId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static GroupFileMemberViewModel? CreateMemberFile(
        string fileId,
        LogTabViewModel? openTab,
        string? storedFilePath,
        DashboardFileProbeResult fileStatus,
        string? selectedFileId,
        bool showFullPath)
    {
        if (openTab != null)
        {
            return new GroupFileMemberViewModel(
                fileId,
                openTab.FileName,
                openTab.FilePath,
                showFullPath,
                isActiveDisplayed: string.Equals(fileId, selectedFileId, StringComparison.Ordinal),
                fileSizeText: GroupFileMemberViewModel.CreateFileSizeText(openTab),
                customDisplayName: openTab.CustomDisplayName);
        }

        if (string.IsNullOrWhiteSpace(storedFilePath))
            return null;

        return new GroupFileMemberViewModel(
            fileId,
            Path.GetFileName(storedFilePath),
            storedFilePath,
            showFullPath,
            fileStatus.ErrorMessage,
            isActiveDisplayed: string.Equals(fileId, selectedFileId, StringComparison.Ordinal));
    }

    private static IReadOnlyDictionary<string, DashboardFileProbeResult> ToProbeResults(
        IReadOnlyDictionary<string, bool> fileExistenceById)
    {
        return fileExistenceById.ToDictionary(
            entry => entry.Key,
            entry => entry.Value ? DashboardFileProbeResult.Found : DashboardFileProbeResult.Missing,
            StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, LogTabViewModel> BuildOpenTabsByFileId(IEnumerable<LogTabViewModel> allTabs)
    {
        var openTabsByFileId = new Dictionary<string, LogTabViewModel>(StringComparer.Ordinal);
        foreach (var tab in allTabs)
        {
            if (!openTabsByFileId.ContainsKey(tab.FileId))
                openTabsByFileId.Add(tab.FileId, tab);
        }

        return openTabsByFileId;
    }

    private LogGroup CloneModelWithName(string name)
    {
        return new LogGroup
        {
            Id = Model.Id,
            Name = name,
            SortOrder = Model.SortOrder,
            ParentGroupId = Model.ParentGroupId,
            Kind = Model.Kind,
            FileIds = Model.FileIds.ToList()
        };
    }

    private void OnStructureCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var memberFilesChanged = ReferenceEquals(sender, MemberFiles);
        if (memberFilesChanged)
            _memberFileSet = null;

        OnPropertyChanged(nameof(CanExpand));
        if (!memberFilesChanged)
            return;

        if (e.Action != NotifyCollectionChangedAction.Reset)
            UpdateErroredMemberFileCount(MemberFiles.Count(member => member?.HasError == true));

        NotifyBatchSelectionChanged();
    }

    private void NotifyBatchSelectionChanged()
    {
        OnPropertyChanged(nameof(BatchSelectedMemberFileCount));
        OnPropertyChanged(nameof(HasBatchSelectedMemberFiles));
    }

    private void UpdateErroredMemberFileCount(int nextCount)
    {
        if (_erroredMemberFileCount == nextCount)
            return;

        _erroredMemberFileCount = nextCount;
        OnPropertyChanged(nameof(ErroredMemberFileCount));
        OnPropertyChanged(nameof(HasErroredMemberFiles));
        OnPropertyChanged(nameof(ErrorCountTag));
    }
}

public partial class GroupFileMemberViewModel : ObservableObject
{
    public string FileId { get; }
    public string FileName { get; }
    public string FilePath { get; }
    public bool ShowFullPath { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(HasCustomDisplayName))]
    private string? _customDisplayName;

    public string DisplayName => LogReader.Core.LogFileDisplayName.Resolve(CustomDisplayName, FilePath, FileId);
    public bool HasCustomDisplayName => !string.IsNullOrWhiteSpace(CustomDisplayName);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _isChecking;

    public bool HasError => ErrorMessage != null;
    public string? HostName { get; }
    public bool HasHostName => !string.IsNullOrWhiteSpace(HostName);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFileSize))]
    private string? _fileSizeText;
    public bool HasFileSize => !string.IsNullOrWhiteSpace(FileSizeText);

    [ObservableProperty]
    private bool _isActiveDisplayed;

    [ObservableProperty]
    private bool _isBatchSelected;

    public GroupFileMemberViewModel(
        string fileId,
        string fileName,
        string filePath,
        bool showFullPath,
        string? errorMessage = null,
        bool isActiveDisplayed = false,
        string? fileSizeText = null,
        string? customDisplayName = null)
    {
        FileId = fileId;
        FileName = fileName;
        FilePath = filePath;
        ShowFullPath = showFullPath;
        ErrorMessage = errorMessage;
        HostName = CreateHostNameText(filePath);
        FileSizeText = fileSizeText;
        _customDisplayName = customDisplayName;
        _isActiveDisplayed = isActiveDisplayed;
    }

    internal void ApplyPresentation(GroupFileMemberViewModel next)
    {
        if (!next.IsChecking || !IsChecking || next.HasPathResolutionError != HasPathResolutionError)
            PresentationRevision++;
        ErrorMessage = next.ErrorMessage;
        IsChecking = next.IsChecking;
        FileSizeText = next.FileSizeText;
        CustomDisplayName = next.CustomDisplayName;
        IsActiveDisplayed = next.IsActiveDisplayed;
        HasPathResolutionError = next.HasPathResolutionError;
        FollowedFile = next.FollowedFile;
        RequiresPathResolution = next.RequiresPathResolution;
    }

    internal long PresentationRevision { get; set; }
    internal bool HasPathResolutionError { get; set; }
    internal LogFileEntry? FollowedFile { get; set; }
    internal bool FollowsDailyFilename => FollowedFile != null;
    internal bool RequiresPathResolution { get; set; }

    public static string? CreateFileSizeText(LogTabViewModel tab)
        => tab.FileSizeBytes == null ? null : FormatFileSize(tab.FileSizeBytes.Value);

    public static string CreateFileSizeText(long fileSizeBytes)
        => FormatFileSize(fileSizeBytes);

    public static string? CreateHostNameText(string filePath)
        => PathHostDisplayResolver.Shared.CreateHostNameText(filePath);

    public static string FormatFileSize(long bytes)
    {
        const decimal OneKb = 1024m;
        const decimal OneMb = OneKb * 1024m;
        const decimal OneGb = OneMb * 1024m;

        if (bytes < 0)
            bytes = 0;

        if (bytes < 1024)
            return string.Format(CultureInfo.CurrentCulture, "{0:N0} bytes", bytes);

        if (bytes < OneMb)
            return string.Format(CultureInfo.CurrentCulture, "{0:N1} KB", bytes / OneKb);

        if (bytes < OneGb)
            return string.Format(CultureInfo.CurrentCulture, "{0:N1} MB", bytes / OneMb);

        return string.Format(CultureInfo.CurrentCulture, "{0:N1} GB", bytes / OneGb);
    }
}
