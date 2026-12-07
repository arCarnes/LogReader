using System.Collections.ObjectModel;
using System.Text.Json;
using LogReader.App.Models;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Repositories;
using LogReader.Infrastructure.Services;
using LogReader.Testing;

namespace LogReader.Tests;

public partial class DashboardWorkspaceServiceTests
{
    [Fact]
    public async Task DisplayName_UpdatesSharedRowsAndTabsWithoutReplacingSelectionOrOrder()
    {
        var entry = new LogFileEntry { Id = "file", FilePath = @"C:\logs\app.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(entry);
        var one = CreateGroup("one", "One", entry.Id);
        var two = CreateGroup("two", "Two", entry.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(one.Model);
        await groupRepo.AddAsync(two.Model);
        var host = new DashboardWorkspaceHostStub(one, two) { ShowFullPathsInDashboard = true };
        using var tab = CreateTab(entry.Id, entry.FilePath, one.Id);
        using var adHoc = CreateTab(entry.Id, entry.FilePath);
        host.Tabs.Add(tab);
        host.Tabs.Add(adHoc);
        host.SelectedTab = tab;
        var activation = new DashboardActivationService(host, fileRepo, groupRepo);
        var workspace = new DashboardWorkspaceService(host, fileRepo, groupRepo, null, null, activation);
        await activation.RefreshAllMemberFilesAsync();
        var member = Assert.Single(one.MemberFiles);
        member.IsBatchSelected = true;
        var timestamp = entry.LastOpenedAt;
        var viewportToken = tab.ViewportRefreshToken;
        await workspace.SetFileDisplayNameAsync(entry.Id, "  Production API  ");
        Assert.Same(member, Assert.Single(one.MemberFiles));
        Assert.True(member.IsBatchSelected);
        Assert.Equal("Production API", member.DisplayName);
        Assert.Equal("Production API", Assert.Single(two.MemberFiles).DisplayName);
        Assert.Equal("Production API", tab.DisplayName);
        Assert.Equal("Production API", adHoc.DisplayName);
        Assert.Equal("app.log", tab.FileName);
        Assert.Equal(entry.FilePath, member.FilePath);
        Assert.Equal(timestamp, entry.LastOpenedAt);
        Assert.Equal(viewportToken, tab.ViewportRefreshToken);
        Assert.Same(tab, host.SelectedTab);
        Assert.Equal(0, host.NotifyFilteredTabsChangedCallCount);
        await workspace.SetFileDisplayNameAsync(entry.Id, null);
        Assert.Equal("app.log", member.DisplayName);
        Assert.False(member.HasCustomDisplayName);
        Assert.Equal("app.log", tab.DisplayName);
    }

    [Fact]
    public async Task DisplayName_DateShiftKeepsBaseMemberNameOnEffectiveTab()
    {
        var basePath = Path.Combine(Path.GetTempPath(), $"WeezTailNameShift_{Guid.NewGuid():N}.log");
        var effectivePath = basePath + DateTime.Today.AddDays(-1).ToString("yyyyMMdd");
        var entry = new LogFileEntry { Id = "base", FilePath = basePath, DisplayName = "API" };
        var effectiveEntry = new LogFileEntry { Id = "effective", FilePath = effectivePath };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(entry);
        await fileRepo.AddAsync(effectiveEntry);
        var dashboard = CreateGroup("one", "One", entry.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);
        var host = new DashboardWorkspaceHostStub(dashboard);
        using var tab = CreateTab(effectiveEntry.Id, effectivePath, dashboard.Id);
        host.Tabs.Add(tab);
        var activation = new DashboardActivationService(host, fileRepo, groupRepo);
        var workspace = new DashboardWorkspaceService(host, fileRepo, groupRepo, null, null, activation);
        await activation.SetDashboardModifierAsync(dashboard, 1,
            [new ReplacementPattern { FindPattern = ".log", ReplacePattern = ".log{yyyyMMdd}" }]);
        var member = Assert.Single(dashboard.MemberFiles);
        Assert.Equal(entry.Id, member.FileId);
        Assert.Equal(effectivePath, member.FilePath);
        Assert.Equal("API", member.DisplayName);
        Assert.Equal("API", tab.DisplayName);
        await workspace.SetFileDisplayNameAsync(member.FileId, "Production API");
        Assert.Equal("Production API", tab.DisplayName);
        Assert.Null(effectiveEntry.DisplayName);
        await activation.ClearDashboardModifierAsync(dashboard);
        Assert.Equal("Production API", Assert.Single(dashboard.MemberFiles).DisplayName);
        Assert.Equal(Path.GetFileName(effectivePath), tab.DisplayName);
    }

    [Fact]
    public async Task DisplayName_ConcurrentOlderFullRefreshDoesNotOverwriteCommittedName()
    {
        var root = Path.Combine(Path.GetTempPath(), $"WeezTailNameRace_{Guid.NewGuid():N}");
        using var scope = AppPaths.BeginTestScope(rootPath: root);
        try
        {
            var fileRepo = new JsonLogFileRepository();
            var entry = await fileRepo.GetOrCreateByPathAsync(Path.Combine(root, "missing.log"));
            var dashboard = CreateGroup("one", "One", entry.Id);
            var groupRepo = new RecordingLogGroupRepository();
            var host = new DashboardWorkspaceHostStub(dashboard);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var activation = new DashboardActivationService(host, fileRepo, groupRepo,
                async paths =>
                {
                    started.SetResult();
                    await release.Task;
                    return paths.ToDictionary(pair => pair.Key, _ => false);
                });
            var workspace = new DashboardWorkspaceService(host, fileRepo, groupRepo, null, null, activation);
            var refresh = activation.RefreshAllMemberFilesAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await workspace.SetFileDisplayNameAsync(entry.Id, "New name");
            release.SetResult();
            await refresh.WaitAsync(TimeSpan.FromSeconds(5));
            var member = Assert.Single(dashboard.MemberFiles);
            Assert.Equal("New name", member.DisplayName);
            Assert.True(member.HasError);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DisplayName_AdHocDateShiftKeepsBaseNameOnEffectiveTab()
    {
        var basePath = Path.Combine(Path.GetTempPath(), $"WeezTailAdHocName_{Guid.NewGuid():N}.log");
        var effectivePath = basePath + DateTime.Today.AddDays(-1).ToString("yyyyMMdd");
        var baseEntry = new LogFileEntry { Id = "base", FilePath = basePath, DisplayName = "API" };
        var effectiveEntry = new LogFileEntry { Id = "effective", FilePath = effectivePath };
        var repo = new StubLogFileRepository();
        await repo.AddAsync(baseEntry);
        await repo.AddAsync(effectiveEntry);
        var host = new DashboardWorkspaceHostStub();
        using var baseTab = CreateTab(baseEntry.Id, basePath);
        using var effectiveTab = CreateTab(effectiveEntry.Id, effectivePath);
        host.Tabs.Add(baseTab);
        var activation = new DashboardActivationService(host, repo, new RecordingLogGroupRepository());
        await activation.SetAdHocModifierAsync(1,
            [new ReplacementPattern { FindPattern = ".log", ReplacePattern = ".log{yyyyMMdd}" }]);
        host.Tabs.Add(effectiveTab);
        await activation.RefreshAllMemberFilesAsync();
        Assert.Equal("API", effectiveTab.DisplayName);
        activation.ApplyCommittedDisplayNames(new Dictionary<string, string?> { [baseEntry.Id] = "Production API" });
        Assert.Equal("Production API", effectiveTab.DisplayName);
        Assert.Null(effectiveEntry.DisplayName);
        await activation.ClearAdHocModifierAsync();
        Assert.Equal(Path.GetFileName(effectivePath), effectiveTab.DisplayName);
    }

    [Theory]
    [InlineData(1, "Imported", "Local")]
    [InlineData(2, "Imported", "Imported")]
    [InlineData(2, null, null)]
    public async Task DisplayName_ImportUsesVersionAndExplicitNamePrecedence(int version, string? name, string? expected)
    {
        var entry = new LogFileEntry { Id = "file", FilePath = @"C:\logs\app.log", DisplayName = "Local" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(entry);
        var groupRepo = new RecordingLogGroupRepository();
        var host = new DashboardWorkspaceHostStub();
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        await service.ApplyImportedViewAsync(new ViewExport
        {
            SchemaVersion = version,
            Groups = [new ViewExportGroup { Name = "Imported", FilePaths = [entry.FilePath] }],
            FileDisplayNames = new() { [entry.FilePath] = name }
        });
        Assert.Equal(expected, entry.DisplayName);
        Assert.Equal(expected ?? "app.log", Assert.Single(Assert.Single(host.Groups).MemberFiles).DisplayName);
    }

    [Fact]
    public async Task DisplayName_ImportFailureRestoresNamesAndPreservesGroups()
    {
        var entry = new LogFileEntry { Id = "file", FilePath = @"C:\logs\app.log", DisplayName = "Local" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(entry);
        var current = CreateGroup("current", "Current", entry.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(current.Model);
        groupRepo.OnReplaceAllAsync = _ => throw new IOException("group write failed");
        var host = new DashboardWorkspaceHostStub(current);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        await Assert.ThrowsAsync<IOException>(() => service.ApplyImportedViewAsync(new ViewExport
        {
            Groups = [new ViewExportGroup { Name = "Imported", FilePaths = [entry.FilePath, @"C:\logs\new.log"] }],
            FileDisplayNames = new() { [entry.FilePath] = "Imported" }
        }));
        Assert.Equal("Local", entry.DisplayName);
        Assert.Equal(entry.Id, Assert.Single(await fileRepo.GetAllAsync()).Id);
        Assert.Equal("Current", Assert.Single(await groupRepo.GetAllAsync()).Name);
        Assert.Same(current, Assert.Single(host.Groups));
    }

    [Fact]
    public async Task DisplayName_OversizedImportRejectsBeforeChangingNamesGroupsOrRegisteringFiles()
    {
        var entry = new LogFileEntry { Id = "file", FilePath = @"C:\logs\app.log", DisplayName = "Local" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(entry);
        var current = CreateGroup("current", "Current", entry.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(current.Model);
        var host = new DashboardWorkspaceHostStub(current);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.ApplyImportedViewAsync(new ViewExport
        {
            Groups = [new ViewExportGroup { Name = "Imported", FilePaths = [entry.FilePath, @"C:\logs\new.log"] }],
            FileDisplayNames = new() { [entry.FilePath] = new string('n', ConfiguredLogLimits.DefaultMaxNameCharacters + 1) }
        }));

        var saved = Assert.Single(await fileRepo.GetAllAsync());
        Assert.Equal(entry.Id, saved.Id);
        Assert.Equal(entry.FilePath, saved.FilePath);
        Assert.Equal("Local", saved.DisplayName);
        var savedGroup = Assert.Single(await groupRepo.GetAllAsync());
        Assert.Equal(current.Id, savedGroup.Id);
        Assert.Equal("Current", savedGroup.Name);
        Assert.Equal(new[] { entry.Id }, savedGroup.FileIds);
        Assert.Equal(0, groupRepo.ReplaceAllCallCount);
        Assert.Same(current, Assert.Single(host.Groups));
    }

    [Fact]
    public async Task DisplayName_FailedSaveKeepsExistingVisibleName()
    {
        var root = Path.Combine(Path.GetTempPath(), $"WeezTailNameFailure_{Guid.NewGuid():N}");
        using var scope = AppPaths.BeginTestScope(rootPath: root);
        try
        {
            var repo = new JsonLogFileRepository();
            var entry = await repo.GetOrCreateByPathAsync(Path.Combine(root, "missing.log"));
            var dashboard = CreateGroup("one", "One", entry.Id);
            var groupRepo = new RecordingLogGroupRepository();
            var host = new DashboardWorkspaceHostStub(dashboard);
            var activation = new DashboardActivationService(host, repo, groupRepo);
            var workspace = new DashboardWorkspaceService(host, repo, groupRepo, null, null, activation);
            await activation.RefreshAllMemberFilesAsync();
            var member = Assert.Single(dashboard.MemberFiles);
            Directory.CreateDirectory(Path.Combine(AppPaths.DataDirectory, "logfiles.json.tmp"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workspace.SetFileDisplayNameAsync(entry.Id, "API"));
            Assert.Equal("missing.log", member.DisplayName);
            Assert.Null(Assert.Single(await repo.GetAllAsync()).DisplayName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ParseBulkFilePaths_TrimsStripsQuotesIgnoresBlankLinesAndDeduplicatesExactPaths()
    {
        var paths = BulkFilePathHelper.Parse(
            string.Join(
                Environment.NewLine,
                "  \"C:\\logs\\app.log\"  ",
                string.Empty,
                " 'C:\\logs\\api.log' ",
                "   C:\\logs\\worker.log   ",
                "\"C:\\logs\\app.log\"",
                "\"   \""));

        Assert.Equal(
            new[]
            {
                @"C:\logs\app.log",
                @"C:\logs\api.log",
                @"C:\logs\worker.log"
            },
            paths);
    }

    [Fact]
    public void ParseBulkFilePaths_ExpandsWildcardPatternsInFileNameOnly()
    {
        var testDir = Path.Combine(Path.GetTempPath(), "WeezTailBulkWildcard_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDir);
        File.WriteAllText(Path.Combine(testDir, "app-1.log"), string.Empty);
        File.WriteAllText(Path.Combine(testDir, "app-2.log"), string.Empty);
        File.WriteAllText(Path.Combine(testDir, "other.txt"), string.Empty);

        try
        {
            var paths = BulkFilePathHelper.Parse(
                string.Join(
                    Environment.NewLine,
                    $"\"{Path.Combine(testDir, "app-?.log")}\"",
                    $"\"{Path.Combine(testDir, "app-1.log")}\""));

            Assert.Equal(
                new[]
                {
                    Path.Combine(testDir, "app-1.log"),
                    Path.Combine(testDir, "app-2.log")
                },
                paths);
        }
        finally
        {
            Directory.Delete(testDir, recursive: true);
        }
    }

    [Fact]
    public void BuildBulkFilePreview_ReportsFoundAndMissingPaths()
    {
        var preview = BulkFilePathHelper.BuildPreview(
            string.Join(
                Environment.NewLine,
                @"C:\logs\app.log",
                @"C:\logs\missing.log"),
            path => string.Equals(path, @"C:\logs\app.log", StringComparison.Ordinal)
                ? DashboardFileProbeResult.Found
                : DashboardFileProbeResult.Missing);

        Assert.Equal(2, preview.ParsedPaths.Count);
        Assert.Equal(1, preview.FoundCount);
        Assert.Equal(1, preview.MissingCount);
        Assert.Collection(
            preview.Items,
            item =>
            {
                Assert.Equal(@"C:\logs\app.log", item.FilePath);
                Assert.True(item.IsFound);
                Assert.Equal(BulkFilePreviewItemStatus.Found, item.Status);
            },
            item =>
            {
                Assert.Equal(@"C:\logs\missing.log", item.FilePath);
                Assert.False(item.IsFound);
                Assert.Equal(BulkFilePreviewItemStatus.Missing, item.Status);
            });
    }

    [Theory]
    [InlineData(@"\\?\C:\logs\app.log")]
    [InlineData(@"\\?\UNC\server\share\app.log")]
    public void BuildBulkFilePreview_ExtendedPathPrefixQuestionMark_IsNotWildcard(string path)
    {
        var preview = BulkFilePathHelper.BuildPreview(
            path,
            candidate => string.Equals(candidate, path, StringComparison.Ordinal)
                ? DashboardFileProbeResult.Found
                : DashboardFileProbeResult.Missing);

        var item = Assert.Single(preview.Items);
        Assert.Equal(path, item.FilePath);
        Assert.Equal(BulkFilePreviewItemStatus.Found, item.Status);
        Assert.Equal(new[] { path }, preview.ParsedPaths);
    }

    [Fact]
    public void BuildBulkFilePreview_DoesNotExpandWildcardDirectorySegments()
    {
        var testDir = Path.Combine(Path.GetTempPath(), "WeezTailBulkPreviewDirWildcard_" + Guid.NewGuid().ToString("N"));
        var nestedDir = Path.Combine(testDir, "service-a");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(nestedDir, "app.log"), string.Empty);

        try
        {
            var preview = BulkFilePathHelper.BuildPreview(
                Path.Combine(testDir, "service-*", "*.log"));

            Assert.Empty(preview.ParsedPaths);
            var item = Assert.Single(preview.Items);
            Assert.Equal(Path.Combine(testDir, "service-*", "*.log"), item.FilePath);
            Assert.Equal(BulkFilePreviewItemStatus.NoMatches, item.Status);
        }
        finally
        {
            Directory.Delete(testDir, recursive: true);
        }
    }

    [Fact]
    public void BuildBulkFilePreview_ReportsWildcardPatternsWithoutMatches()
    {
        var testDir = Path.Combine(Path.GetTempPath(), "WeezTailBulkPreview_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDir);

        try
        {
            var preview = BulkFilePathHelper.BuildPreview(
                Path.Combine(testDir, "*.log"));

            Assert.Empty(preview.ParsedPaths);
            var item = Assert.Single(preview.Items);
            Assert.Equal(Path.Combine(testDir, "*.log"), item.FilePath);
            Assert.Equal(BulkFilePreviewItemStatus.NoMatches, item.Status);
            Assert.False(item.IsFound);
        }
        finally
        {
            Directory.Delete(testDir, recursive: true);
        }
    }

    [Fact]
    public void ParseBulkFilePaths_DeduplicatesCaseInsensitivePaths()
    {
        var paths = BulkFilePathHelper.Parse(
            string.Join(
                Environment.NewLine,
                @"C:\Logs\App.log",
                @"c:\logs\app.log"));

        var path = Assert.Single(paths);
        Assert.Equal(@"C:\Logs\App.log", path);
    }

    [Fact]
    public void BuildBulkFilePreview_DeduplicatesCaseInsensitivePaths()
    {
        var preview = BulkFilePathHelper.BuildPreview(
            string.Join(
                Environment.NewLine,
                @"C:\Logs\App.log",
                @"c:\logs\app.log"),
            _ => DashboardFileProbeResult.Found);

        var item = Assert.Single(preview.Items);
        Assert.Equal(@"C:\Logs\App.log", item.FilePath);
        Assert.Equal(new[] { @"C:\Logs\App.log" }, preview.ParsedPaths);
    }

    [Fact]
    public void BuildBulkFilePreview_ReportsProbeStatuses()
    {
        var preview = BulkFilePathHelper.BuildPreview(
            string.Join(
                Environment.NewLine,
                @"C:\logs\found.log",
                @"C:\logs\missing.log",
                @"C:\logs\denied.log",
                @"C:\logs\invalid.log",
                @"C:\logs\unavailable.log"),
            path => Path.GetFileName(path) switch
            {
                "found.log" => DashboardFileProbeResult.Found,
                "missing.log" => DashboardFileProbeResult.Missing,
                "denied.log" => DashboardFileProbeResult.AccessDenied,
                "invalid.log" => DashboardFileProbeResult.InvalidPath,
                "unavailable.log" => DashboardFileProbeResult.Unavailable,
                _ => DashboardFileProbeResult.Missing
            });

        Assert.Equal(5, preview.ParsedPaths.Count);
        Assert.Equal(1, preview.FoundCount);
        Assert.Equal(1, preview.MissingCount);
        Assert.Equal(3, preview.UnavailableCount);
        Assert.Collection(
            preview.Items,
            item => Assert.Equal(BulkFilePreviewItemStatus.Found, item.Status),
            item => Assert.Equal(BulkFilePreviewItemStatus.Missing, item.Status),
            item => Assert.Equal(BulkFilePreviewItemStatus.AccessDenied, item.Status),
            item => Assert.Equal(BulkFilePreviewItemStatus.InvalidPath, item.Status),
            item => Assert.Equal(BulkFilePreviewItemStatus.Unavailable, item.Status));
    }

    [Fact]
    public void BuildBulkFilePreview_ReportsWildcardExpansionFailures()
    {
        var preview = BulkFilePathHelper.BuildPreview("bad\0path\\*.log");

        Assert.Empty(preview.ParsedPaths);
        var item = Assert.Single(preview.Items);
        Assert.Equal(BulkFilePreviewItemStatus.InvalidPath, item.Status);
    }

    [Fact]
    public async Task RemoveFileFromDashboardAsync_RemovesMembershipPersistsAndRefreshesMemberFiles()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();
        Assert.Equal(new[] { fileA.Id, fileB.Id }, dashboard.MemberFiles.Select(member => member.FileId).ToArray());

        await service.RemoveFileFromDashboardAsync(dashboard, fileA.Id);

        Assert.Equal(new[] { fileB.Id }, dashboard.Model.FileIds);
        Assert.Equal(new[] { fileB.Id }, dashboard.MemberFiles.Select(member => member.FileId).ToArray());

        var persisted = await groupRepo.GetByIdAsync(dashboard.Id);
        Assert.NotNull(persisted);
        Assert.Equal(new[] { fileB.Id }, persisted!.FileIds);
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);
        Assert.Equal(0, groupRepo.UpdateCallCount);
    }

    [Fact]
    public async Task RemoveFilesFromDashboardAsync_RemovesMembershipsPersistsOnceAndRefreshesMemberFiles()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id, fileC.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();

        await service.RemoveFilesFromDashboardAsync(dashboard, new[] { fileA.Id, fileC.Id, fileA.Id });

        Assert.Equal(new[] { fileB.Id }, dashboard.Model.FileIds);
        Assert.Equal(new[] { fileB.Id }, dashboard.MemberFiles.Select(member => member.FileId).ToArray());

        var persisted = await groupRepo.GetByIdAsync(dashboard.Id);
        Assert.NotNull(persisted);
        Assert.Equal(new[] { fileB.Id }, persisted!.FileIds);
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);
        Assert.Equal(0, groupRepo.UpdateCallCount);
    }

    [Fact]
    public async Task ReorderFilesInDashboardAsync_ReordersMembershipPersistsAndRefreshesMemberFiles()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id, fileC.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();

        await service.ReorderFilesInDashboardAsync(dashboard, new[] { fileC.Id }, fileA.Id, DropPlacement.Before);

        Assert.Equal(new[] { fileC.Id, fileA.Id, fileB.Id }, dashboard.Model.FileIds);
        Assert.Equal(
            new[] { fileC.Id, fileA.Id, fileB.Id },
            dashboard.MemberFiles.Select(member => member.FileId).ToArray());

        var persisted = await groupRepo.GetByIdAsync(dashboard.Id);
        Assert.NotNull(persisted);
        Assert.Equal(new[] { fileC.Id, fileA.Id, fileB.Id }, persisted!.FileIds);
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);
        Assert.Equal(0, groupRepo.UpdateCallCount);
    }

    [Fact]
    public async Task ReorderFilesInDashboardAsync_NoOpDrop_DoesNotPersistChanges()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();
        await service.ReorderFilesInDashboardAsync(dashboard, new[] { fileA.Id }, fileB.Id, DropPlacement.Before);

        Assert.Equal(new[] { fileA.Id, fileB.Id }, dashboard.Model.FileIds);
        Assert.Equal(0, groupRepo.UpdateCallCount);
    }

    [Fact]
    public async Task ReorderFilesInDashboardAsync_MovesSelectedBlockPersistsAndNotifiesOnce()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileD = new LogFileEntry { FilePath = @"C:\logs\d.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);
        await fileRepo.AddAsync(fileD);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id, fileC.Id, fileD.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();
        var moved = await service.ReorderFilesInDashboardAsync(
            dashboard,
            new[] { fileD.Id, fileB.Id },
            fileA.Id,
            DropPlacement.Before);

        Assert.True(moved);
        Assert.Equal(new[] { fileB.Id, fileD.Id, fileA.Id, fileC.Id }, dashboard.Model.FileIds);
        Assert.Equal(new[] { fileB.Id, fileD.Id, fileA.Id, fileC.Id }, dashboard.MemberFiles.Select(member => member.FileId).ToArray());
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);
        Assert.Equal(0, groupRepo.UpdateCallCount);
        Assert.Equal(1, host.NotifyFilteredTabsChangedCallCount);
    }

    [Fact]
    public async Task ReorderFilesInDashboardAsync_MissingFileEntry_RemainsPresentAtNewPosition()
    {
        var missingEntry = new LogFileEntry { FilePath = @"C:\logs\missing.log" };
        var foundEntry = new LogFileEntry { FilePath = @"C:\logs\found.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(missingEntry);
        await fileRepo.AddAsync(foundEntry);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", missingEntry.Id, foundEntry.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);
        Func<IReadOnlyDictionary<string, string>, Task<Dictionary<string, bool>>> buildFileExistenceMapAsync = _ => Task.FromResult(
            new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [missingEntry.Id] = false,
                [foundEntry.Id] = true
            });

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(
            host,
            fileRepo,
            groupRepo,
            buildFileExistenceMapAsync);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo, buildFileExistenceMapAsync);

        await activationService.RefreshAllMemberFilesAsync();
        await service.ReorderFilesInDashboardAsync(dashboard, new[] { missingEntry.Id }, foundEntry.Id, DropPlacement.After);

        Assert.Equal(new[] { foundEntry.Id, missingEntry.Id }, dashboard.Model.FileIds);
        Assert.Equal(new[] { foundEntry.Id, missingEntry.Id }, dashboard.MemberFiles.Select(member => member.FileId).ToArray());
        Assert.True(dashboard.MemberFiles.Last().HasError);
    }

    [Fact]
    public async Task RefreshAllMemberFilesAsync_InaccessibleFile_ReportsAccessDeniedInsteadOfMissing()
    {
        var deniedEntry = new LogFileEntry { FilePath = @"\\server\share\denied.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(deniedEntry);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", deniedEntry.Id);
        Func<IReadOnlyDictionary<string, string>, Task<Dictionary<string, DashboardFileProbeResult>>> buildFileProbeMapAsync =
            _ => Task.FromResult(
                new Dictionary<string, DashboardFileProbeResult>(StringComparer.Ordinal)
                {
                    [deniedEntry.Id] = DashboardFileProbeResult.AccessDenied
                });

        var host = new DashboardWorkspaceHostStub(dashboard);
        var activationService = new DashboardActivationService(host, fileRepo, new StubLogGroupRepository(), buildFileProbeMapAsync);

        await activationService.RefreshAllMemberFilesAsync();

        var member = Assert.Single(dashboard.MemberFiles);
        Assert.True(member.HasError);
        Assert.Equal("File unavailable: access denied", member.ErrorMessage);
    }

    [Fact]
    public async Task MoveFilesBetweenDashboardsAsync_DropOnDashboardRow_AppendsToTargetAndRemovesFromSource()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);

        var source = CreateGroup("dashboard-1", "Source", fileA.Id, fileB.Id);
        var target = CreateGroup("dashboard-2", "Target", fileC.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(source.Model);
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(source, target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();
        await service.MoveFilesBetweenDashboardsAsync(source, target, new[] { fileA.Id }, targetFileId: null, DropPlacement.Inside);

        Assert.Equal(new[] { fileB.Id }, source.Model.FileIds);
        Assert.Equal(new[] { fileC.Id, fileA.Id }, target.Model.FileIds);
        Assert.Equal(new[] { fileB.Id }, source.MemberFiles.Select(member => member.FileId).ToArray());
        Assert.Equal(new[] { fileC.Id, fileA.Id }, target.MemberFiles.Select(member => member.FileId).ToArray());
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);
        Assert.Equal(0, groupRepo.UpdateCallCount);
    }

    [Theory]
    [InlineData(DropPlacement.Before)]
    [InlineData(DropPlacement.After)]
    public async Task MoveFilesBetweenDashboardsAsync_DropOnTargetFile_InsertsAtRequestedPosition(DropPlacement placement)
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileD = new LogFileEntry { FilePath = @"C:\logs\d.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);
        await fileRepo.AddAsync(fileD);

        var source = CreateGroup("dashboard-1", "Source", fileA.Id);
        var target = CreateGroup("dashboard-2", "Target", fileB.Id, fileC.Id, fileD.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(source.Model);
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(source, target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();
        await service.MoveFilesBetweenDashboardsAsync(source, target, new[] { fileA.Id }, fileC.Id, placement);

        Assert.Empty(source.Model.FileIds);
        Assert.Equal(
            placement == DropPlacement.Before
                ? new[] { fileB.Id, fileA.Id, fileC.Id, fileD.Id }
                : new[] { fileB.Id, fileC.Id, fileA.Id, fileD.Id },
            target.Model.FileIds);
    }

    [Fact]
    public async Task MoveFilesBetweenDashboardsAsync_WhenTargetAlreadyContainsFile_DoesNotPersistOrChangeMembership()
    {
        var shared = new LogFileEntry { FilePath = @"C:\logs\shared.log" };
        var other = new LogFileEntry { FilePath = @"C:\logs\other.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(shared);
        await fileRepo.AddAsync(other);

        var source = CreateGroup("dashboard-1", "Source", shared.Id);
        var target = CreateGroup("dashboard-2", "Target", other.Id, shared.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(source.Model);
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(source, target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();
        await service.MoveFilesBetweenDashboardsAsync(source, target, new[] { shared.Id }, targetFileId: null, DropPlacement.Inside);

        Assert.Equal(new[] { shared.Id }, source.Model.FileIds);
        Assert.Equal(new[] { other.Id, shared.Id }, target.Model.FileIds);
        Assert.Equal(0, groupRepo.UpdateCallCount);
    }

    [Theory]
    [InlineData(DropPlacement.Before)]
    [InlineData(DropPlacement.After)]
    public async Task MoveFilesBetweenDashboardsAsync_DropOnTargetFile_InsertsSelectedBlockAtRequestedPosition(DropPlacement placement)
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileD = new LogFileEntry { FilePath = @"C:\logs\d.log" };
        var fileE = new LogFileEntry { FilePath = @"C:\logs\e.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);
        await fileRepo.AddAsync(fileD);
        await fileRepo.AddAsync(fileE);

        var source = CreateGroup("dashboard-1", "Source", fileA.Id, fileB.Id, fileC.Id);
        var target = CreateGroup("dashboard-2", "Target", fileD.Id, fileE.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(source.Model);
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(source, target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();
        var moved = await service.MoveFilesBetweenDashboardsAsync(
            source,
            target,
            new[] { fileC.Id, fileA.Id },
            fileE.Id,
            placement);

        Assert.True(moved);
        Assert.Equal(new[] { fileB.Id }, source.Model.FileIds);
        Assert.Equal(
            placement == DropPlacement.Before
                ? new[] { fileD.Id, fileA.Id, fileC.Id, fileE.Id }
                : new[] { fileD.Id, fileE.Id, fileA.Id, fileC.Id },
            target.Model.FileIds);
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);
        Assert.Equal(0, groupRepo.UpdateCallCount);
        Assert.Equal(1, host.NotifyFilteredTabsChangedCallCount);
    }

    [Fact]
    public async Task MoveFilesBetweenDashboardsAsync_DropOnDashboardRow_AppendsSelectedBlock()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);

        var source = CreateGroup("dashboard-1", "Source", fileA.Id, fileB.Id);
        var target = CreateGroup("dashboard-2", "Target", fileC.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(source.Model);
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(source, target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();
        var moved = await service.MoveFilesBetweenDashboardsAsync(
            source,
            target,
            new[] { fileB.Id, fileA.Id },
            targetFileId: null,
            DropPlacement.Inside);

        Assert.True(moved);
        Assert.Empty(source.Model.FileIds);
        Assert.Equal(new[] { fileC.Id, fileA.Id, fileB.Id }, target.Model.FileIds);
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);
        Assert.Equal(0, groupRepo.UpdateCallCount);
        Assert.Equal(1, host.NotifyFilteredTabsChangedCallCount);
    }

    [Fact]
    public async Task MoveFilesBetweenDashboardsAsync_WhenTargetAlreadyContainsAnyFile_DoesNotPersistOrChangeMembership()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);

        var source = CreateGroup("dashboard-1", "Source", fileA.Id, fileB.Id);
        var target = CreateGroup("dashboard-2", "Target", fileC.Id, fileB.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(source.Model);
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(source, target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);
        var activationService = new DashboardActivationService(host, fileRepo, groupRepo);

        await activationService.RefreshAllMemberFilesAsync();
        var moved = await service.MoveFilesBetweenDashboardsAsync(
            source,
            target,
            new[] { fileA.Id, fileB.Id },
            targetFileId: null,
            DropPlacement.Inside);

        Assert.False(moved);
        Assert.Equal(new[] { fileA.Id, fileB.Id }, source.Model.FileIds);
        Assert.Equal(new[] { fileC.Id, fileB.Id }, target.Model.FileIds);
        Assert.Equal(0, groupRepo.UpdateCallCount);
        Assert.Equal(0, host.NotifyFilteredTabsChangedCallCount);
    }

    [Fact]
    public async Task MoveFilesBetweenDashboardsAsync_WhenReplacementFails_LeavesPersistedAndLiveMembershipUnchanged()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);

        var source = CreateGroup("dashboard-1", "Source", fileA.Id);
        var target = CreateGroup("dashboard-2", "Target", fileB.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(source.Model);
        await groupRepo.AddAsync(target.Model);
        groupRepo.OnReplaceAllAsync = _ => throw new IOException("replace failed");

        var host = new DashboardWorkspaceHostStub(source, target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await Assert.ThrowsAsync<IOException>(() => service.MoveFilesBetweenDashboardsAsync(
            source,
            target,
            new[] { fileA.Id },
            targetFileId: null,
            DropPlacement.Inside));

        Assert.Equal(new[] { fileA.Id }, source.Model.FileIds);
        Assert.Equal(new[] { fileB.Id }, target.Model.FileIds);
        var persisted = await groupRepo.GetAllAsync();
        Assert.Equal(new[] { fileA.Id }, persisted.Single(group => group.Id == source.Id).FileIds);
        Assert.Equal(new[] { fileB.Id }, persisted.Single(group => group.Id == target.Id).FileIds);
        Assert.Equal(0, host.NotifyFilteredTabsChangedCallCount);
    }

    [Fact]
    public async Task MoveFilesBetweenDashboardsAsync_OverlappingMovesCommitInOrderWithoutLostMembership()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);

        var source = CreateGroup("dashboard-1", "Source", fileA.Id, fileB.Id);
        var target = CreateGroup("dashboard-2", "Target", fileC.Id);
        var firstReplacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstReplacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementCall = 0;
        var groupRepo = new RecordingLogGroupRepository
        {
            OnReplaceAllAsync = async _ =>
            {
                if (Interlocked.Increment(ref replacementCall) != 1)
                    return;

                firstReplacementStarted.SetResult();
                await releaseFirstReplacement.Task;
            }
        };
        await groupRepo.AddAsync(source.Model);
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(source, target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        var firstMove = service.MoveFilesBetweenDashboardsAsync(
            source,
            target,
            new[] { fileA.Id },
            targetFileId: null,
            DropPlacement.Inside);
        await firstReplacementStarted.Task;

        var secondMove = service.MoveFilesBetweenDashboardsAsync(
            source,
            target,
            new[] { fileB.Id },
            targetFileId: null,
            DropPlacement.Inside);
        await Task.Yield();
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);

        releaseFirstReplacement.SetResult();
        Assert.True(await firstMove);
        Assert.True(await secondMove);

        Assert.Empty(source.Model.FileIds);
        Assert.Equal(new[] { fileC.Id, fileA.Id, fileB.Id }, target.Model.FileIds);
        var persisted = await groupRepo.GetAllAsync();
        Assert.Empty(persisted.Single(group => group.Id == source.Id).FileIds);
        Assert.Equal(
            new[] { fileC.Id, fileA.Id, fileB.Id },
            persisted.Single(group => group.Id == target.Id).FileIds);
        Assert.Equal(2, groupRepo.ReplaceAllCallCount);
    }

    [Fact]
    public async Task MoveGroupUpAsync_PersistsOneSnapshotBeforeRebuildingPresentation()
    {
        var first = CreateGroup("dashboard-1", "First");
        first.Model.SortOrder = 0;
        var second = CreateGroup("dashboard-2", "Second");
        second.Model.SortOrder = 1;
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(first.Model);
        await groupRepo.AddAsync(second.Model);

        var host = new DashboardWorkspaceHostStub(first, second);
        var service = new DashboardWorkspaceService(host, new StubLogFileRepository(), groupRepo);

        await service.MoveGroupUpAsync(second);

        Assert.Equal(new[] { second.Id, first.Id }, host.Groups.Select(group => group.Id).ToArray());
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);
        Assert.Equal(0, groupRepo.UpdateCallCount);
    }

    [Fact]
    public async Task MoveGroupUpAsync_WhenReplacementFails_LeavesPersistedAndLiveOrderingUnchanged()
    {
        var first = CreateGroup("dashboard-1", "First");
        first.Model.SortOrder = 0;
        var second = CreateGroup("dashboard-2", "Second");
        second.Model.SortOrder = 1;
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(first.Model);
        await groupRepo.AddAsync(second.Model);
        groupRepo.OnReplaceAllAsync = _ => throw new IOException("replace failed");

        var host = new DashboardWorkspaceHostStub(first, second);
        var service = new DashboardWorkspaceService(host, new StubLogFileRepository(), groupRepo);

        await Assert.ThrowsAsync<IOException>(() => service.MoveGroupUpAsync(second));

        Assert.Equal(new[] { first.Id, second.Id }, host.Groups.Select(group => group.Id).ToArray());
        Assert.Equal(0, first.Model.SortOrder);
        Assert.Equal(1, second.Model.SortOrder);
        var persisted = await groupRepo.GetAllAsync();
        Assert.Equal(0, persisted.Single(group => group.Id == first.Id).SortOrder);
        Assert.Equal(1, persisted.Single(group => group.Id == second.Id).SortOrder);
    }

    [Fact]
    public async Task RenameAndMoveGroupAsync_OverlappingCommandsCommitTheRenamedSnapshotInOrder()
    {
        var first = CreateGroup("dashboard-1", "First");
        first.Model.SortOrder = 0;
        var second = CreateGroup("dashboard-2", "Second");
        second.Model.SortOrder = 1;
        var firstReplacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstReplacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementCall = 0;
        var groupRepo = new RecordingLogGroupRepository
        {
            OnReplaceAllAsync = async _ =>
            {
                if (Interlocked.Increment(ref replacementCall) != 1)
                    return;

                firstReplacementStarted.SetResult();
                await releaseFirstReplacement.Task;
            }
        };
        await groupRepo.AddAsync(first.Model);
        await groupRepo.AddAsync(second.Model);
        var host = new DashboardWorkspaceHostStub();
        var service = new DashboardWorkspaceService(host, new StubLogFileRepository(), groupRepo);
        service.RebuildGroupsCollection(await groupRepo.GetAllAsync());
        var currentFirst = host.Groups.Single(group => group.Id == first.Id);
        currentFirst.BeginEdit();
        currentFirst.EditName = "Renamed";

        var rename = currentFirst.CommitEditAsync();
        await firstReplacementStarted.Task;
        var move = service.MoveGroupDownAsync(currentFirst);
        await Task.Yield();
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);

        releaseFirstReplacement.SetResult();
        await rename;
        await move;

        Assert.Equal(new[] { second.Id, first.Id }, host.Groups.Select(group => group.Id).ToArray());
        Assert.Equal("Renamed", host.Groups.Single(group => group.Id == first.Id).Name);
        var persisted = await groupRepo.GetAllAsync();
        Assert.Equal("Renamed", persisted.Single(group => group.Id == first.Id).Name);
        Assert.Equal(2, groupRepo.ReplaceAllCallCount);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("remove")]
    [InlineData("copy")]
    [InlineData("reorder")]
    public async Task SingleDashboardMembershipMutation_WhenReplacementFails_LeavesLiveAndPersistedStateUnchanged(
        string operation)
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);
        groupRepo.OnReplaceAllAsync = _ => throw new IOException("replace failed");
        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        Task<bool> MutationAsync() => operation switch
        {
            "add" => service.AddFilesToDashboardAsync(dashboard, new[] { fileC.FilePath }),
            "remove" => service.RemoveFilesFromDashboardAsync(dashboard, new[] { fileA.Id }),
            "copy" => service.CopyFileToDashboardAsync(dashboard, fileC.Id),
            "reorder" => service.ReorderFilesInDashboardAsync(
                dashboard,
                new[] { fileA.Id },
                fileB.Id,
                DropPlacement.After),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        await Assert.ThrowsAsync<IOException>(MutationAsync);

        Assert.Equal(new[] { fileA.Id, fileB.Id }, dashboard.Model.FileIds);
        var persisted = Assert.Single(await groupRepo.GetAllAsync());
        Assert.Equal(new[] { fileA.Id, fileB.Id }, persisted.FileIds);
        Assert.Equal(0, host.NotifyFilteredTabsChangedCallCount);
    }

    [Theory]
    [InlineData("add")]
    [InlineData("copy-path")]
    public async Task PathBasedMembershipMutation_WhenReplacementFails_RemovesOnlyItsNewCatalogEntry(string operation)
    {
        const string newPath = @"C:\logs\new.log";
        var existing = new LogFileEntry { FilePath = @"C:\logs\existing.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(existing);
        var dashboard = CreateGroup("dashboard-1", "Dashboard", existing.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);
        groupRepo.OnReplaceAllAsync = _ => throw new IOException("replace failed");
        var service = new DashboardWorkspaceService(
            new DashboardWorkspaceHostStub(dashboard),
            fileRepo,
            groupRepo);

        Task<bool> MutationAsync() => operation == "add"
            ? service.AddFilesToDashboardAsync(dashboard, new[] { newPath })
            : service.CopyFilePathToDashboardAsync(dashboard, newPath);

        await Assert.ThrowsAsync<IOException>(MutationAsync);

        var catalog = await fileRepo.GetByPathsAsync(new[] { existing.FilePath, newPath });
        Assert.Contains(existing.FilePath, catalog.Keys);
        Assert.DoesNotContain(newPath, catalog.Keys);
        Assert.Equal(new[] { existing.Id }, dashboard.Model.FileIds);
    }

    [Fact]
    public async Task CopyFileToDashboardAsync_OverlappingCopiesCommitWithoutLosingTheFirstCopy()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileC = new LogFileEntry { FilePath = @"C:\logs\c.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        await fileRepo.AddAsync(fileC);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileC.Id);
        var firstReplacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstReplacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementCall = 0;
        var groupRepo = new RecordingLogGroupRepository
        {
            OnReplaceAllAsync = async _ =>
            {
                if (Interlocked.Increment(ref replacementCall) != 1)
                    return;

                firstReplacementStarted.SetResult();
                await releaseFirstReplacement.Task;
            }
        };
        await groupRepo.AddAsync(dashboard.Model);
        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        var firstCopy = service.CopyFileToDashboardAsync(dashboard, fileA.Id);
        await firstReplacementStarted.Task;
        var secondCopy = service.CopyFileToDashboardAsync(dashboard, fileB.Id);
        await Task.Yield();
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);

        releaseFirstReplacement.SetResult();
        Assert.True(await firstCopy);
        Assert.True(await secondCopy);

        Assert.Equal(new[] { fileC.Id, fileA.Id, fileB.Id }, dashboard.Model.FileIds);
        Assert.Equal(
            new[] { fileC.Id, fileA.Id, fileB.Id },
            Assert.Single(await groupRepo.GetAllAsync()).FileIds);
        Assert.Equal(2, groupRepo.ReplaceAllCallCount);
    }

    [Fact]
    public async Task DeleteGroupAsync_WhenPersistenceFails_KeepsActiveScopeAndTreeUnchanged()
    {
        var dashboard = CreateGroup("dashboard-1", "Dashboard");
        var groupRepo = new RecordingLogGroupRepository
        {
            OnDeleteAsync = _ => throw new IOException("delete failed")
        };
        await groupRepo.AddAsync(dashboard.Model);
        var host = new DashboardWorkspaceHostStub(dashboard)
        {
            ActiveDashboardId = dashboard.Id
        };
        var service = new DashboardWorkspaceService(host, new StubLogFileRepository(), groupRepo);

        await Assert.ThrowsAsync<IOException>(() => service.DeleteGroupAsync(dashboard));

        Assert.Equal(dashboard.Id, host.ActiveDashboardId);
        Assert.Same(dashboard, Assert.Single(host.Groups));
        Assert.Equal(dashboard.Id, Assert.Single(await groupRepo.GetAllAsync()).Id);
    }

    [Fact]
    public async Task RepairDashboardFileIdsAsync_WhenReplacementFails_LeavesLiveAndPersistedIdsUnchanged()
    {
        const string legacyFileId = "legacy-file-id";
        var canonicalEntry = new LogFileEntry { FilePath = @"C:\logs\app.log" };
        var fileRepo = new StubLogFileRepository();
        var dashboard = CreateGroup("dashboard-1", "Dashboard", legacyFileId);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);
        groupRepo.OnReplaceAllAsync = _ => throw new IOException("replace failed");
        var service = new DashboardWorkspaceService(
            new DashboardWorkspaceHostStub(dashboard),
            fileRepo,
            groupRepo);

        await Assert.ThrowsAsync<IOException>(() => service.RepairDashboardFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [legacyFileId] = canonicalEntry.FilePath
            }));

        Assert.Equal(new[] { legacyFileId }, dashboard.Model.FileIds);
        Assert.Equal(new[] { legacyFileId }, Assert.Single(await groupRepo.GetAllAsync()).FileIds);
        Assert.Empty(await fileRepo.GetByPathsAsync(new[] { canonicalEntry.FilePath }));
    }

    [Fact]
    public async Task AddFilesToDashboardAsync_SkipsPathsAlreadyPresentInDashboard()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.AddFilesToDashboardAsync(
            dashboard,
            new[]
            {
                @"C:\logs\a.log",
                @"C:\logs\b.log",
                @"C:\logs\b.log"
            });

        Assert.Equal(new[] { fileA.Id, fileB.Id }, dashboard.Model.FileIds);
        Assert.Equal(1, groupRepo.ReplaceAllCallCount);
        Assert.Equal(0, groupRepo.UpdateCallCount);
    }

    [Fact]
    public async Task AddFilesToDashboardAsync_PreservesExistingIdsMissingFromTheCatalog()
    {
        const string missingCatalogId = "missing-catalog-id";
        var file = new LogFileEntry { FilePath = @"C:\logs\app.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(file);
        var dashboard = CreateGroup("dashboard-1", "Dashboard", missingCatalogId);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);
        var service = new DashboardWorkspaceService(
            new DashboardWorkspaceHostStub(dashboard),
            fileRepo,
            groupRepo);

        Assert.True(await service.AddFilesToDashboardAsync(dashboard, new[] { file.FilePath }));

        Assert.Equal(new[] { file.Id, missingCatalogId }, dashboard.Model.FileIds);
        Assert.Equal(
            new[] { file.Id, missingCatalogId },
            Assert.Single(await groupRepo.GetAllAsync()).FileIds);
    }

    [Fact]
    public async Task AddFilesToDashboardAsync_SortsAddedFilesByFileNameNaturally()
    {
        var file1 = new LogFileEntry { FilePath = @"C:\logs\instance1.log" };
        var file2 = new LogFileEntry { FilePath = @"C:\logs\instance2.log" };
        var file10 = new LogFileEntry { FilePath = @"C:\logs\instance10.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(file1);
        await fileRepo.AddAsync(file2);
        await fileRepo.AddAsync(file10);

        var dashboard = CreateGroup("dashboard-1", "Dashboard");
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.AddFilesToDashboardAsync(
            dashboard,
            new[]
            {
                @"C:\logs\instance10.log",
                @"C:\logs\instance2.log",
                @"C:\logs\instance1.log"
            });

        Assert.Equal(
            new[] { file1.Id, file2.Id, file10.Id },
            dashboard.Model.FileIds);
    }

    [Fact]
    public async Task AddFilesToDashboardAsync_ResortsExistingDashboardFilesAfterAdd()
    {
        var file1 = new LogFileEntry { FilePath = @"C:\logs\instance1.log" };
        var file2 = new LogFileEntry { FilePath = @"C:\logs\instance2.log" };
        var file10 = new LogFileEntry { FilePath = @"C:\logs\instance10.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(file1);
        await fileRepo.AddAsync(file2);
        await fileRepo.AddAsync(file10);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", file10.Id, file1.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.AddFilesToDashboardAsync(
            dashboard,
            new[]
            {
                @"C:\logs\instance2.log"
            });

        Assert.Equal(
            new[] { file1.Id, file2.Id, file10.Id },
            dashboard.Model.FileIds);
    }

    [Fact]
    public async Task AddFilesToDashboardAsync_ReusesExistingLogFileEntryAcrossDashboards()
    {
        var fileRepo = new StubLogFileRepository();
        var existingEntry = await fileRepo.GetOrCreateByPathAsync(@"C:\logs\shared.log");
        var firstDashboard = CreateGroup("dashboard-1", "First Dashboard");
        var secondDashboard = CreateGroup("dashboard-2", "Second Dashboard");
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(firstDashboard.Model);
        await groupRepo.AddAsync(secondDashboard.Model);

        var host = new DashboardWorkspaceHostStub(firstDashboard, secondDashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.AddFilesToDashboardAsync(firstDashboard, new[] { existingEntry.FilePath });
        await service.AddFilesToDashboardAsync(secondDashboard, new[] { existingEntry.FilePath });

        Assert.Equal(new[] { existingEntry.Id }, firstDashboard.Model.FileIds);
        Assert.Equal(new[] { existingEntry.Id }, secondDashboard.Model.FileIds);
        Assert.Single(await fileRepo.GetAllAsync());
    }

    [Fact]
    public async Task CopyFileToDashboardAsync_AddsSharedFileIdWithoutRemovingSource()
    {
        var shared = new LogFileEntry { FilePath = @"C:\logs\shared.log" };
        var other = new LogFileEntry { FilePath = @"C:\logs\other.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(shared);
        await fileRepo.AddAsync(other);
        var source = CreateGroup("dashboard-1", "Source", shared.Id);
        var target = CreateGroup("dashboard-2", "Target", other.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(source.Model);
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(source, target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.CopyFileToDashboardAsync(target, shared.Id);

        Assert.Equal(new[] { shared.Id }, source.Model.FileIds);
        Assert.Equal(new[] { other.Id, shared.Id }, target.Model.FileIds);
    }

    [Fact]
    public async Task CopyFileToDashboardAsync_WhenTargetAlreadyContainsFile_DoesNotPersistOrDuplicate()
    {
        var shared = new LogFileEntry { FilePath = @"C:\logs\shared.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(shared);
        var target = CreateGroup("dashboard-1", "Target", shared.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.CopyFileToDashboardAsync(target, shared.Id);

        Assert.Equal(new[] { shared.Id }, target.Model.FileIds);
        Assert.Equal(0, groupRepo.UpdateCallCount);
    }

    [Fact]
    public async Task CopyFilePathToDashboardAsync_ReusesExistingCatalogEntryForAdHocPath()
    {
        var fileRepo = new StubLogFileRepository();
        var existingEntry = await fileRepo.GetOrCreateByPathAsync(@"C:\logs\adhoc.log");
        var target = CreateGroup("dashboard-1", "Target");
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(target.Model);

        var host = new DashboardWorkspaceHostStub(target);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.CopyFilePathToDashboardAsync(target, @"C:\logs\adhoc.log");

        Assert.Equal(new[] { existingEntry.Id }, target.Model.FileIds);
        Assert.Single(await fileRepo.GetAllAsync());
    }

    [Fact]
    public async Task DuplicateGroupAsync_Dashboard_CopiesFileIdsWithUniqueNameAndNewId()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);
        var existingCopy = CreateGroup("dashboard-copy", "Dashboard Copy");
        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);
        await groupRepo.AddAsync(existingCopy.Model);

        var host = new DashboardWorkspaceHostStub(dashboard, existingCopy);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.DuplicateGroupAsync(dashboard);

        var persisted = await groupRepo.GetAllAsync();
        var duplicate = persisted.Single(group => group.Name == "Dashboard Copy 2");
        Assert.NotEqual(dashboard.Id, duplicate.Id);
        Assert.Equal(new[] { fileA.Id, fileB.Id }, duplicate.FileIds);
        Assert.Equal(
            new[] { "Dashboard", "Dashboard Copy 2", "Dashboard Copy" },
            host.Groups.Select(group => group.Name).ToArray());
    }

    [Fact]
    public async Task DuplicateGroupAsync_Folder_CopiesSubtreeWithNewIdsAndPreservedMembership()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        var folder = CreateGroup("folder-1", "Folder", LogGroupKind.Branch);
        var dashboard = CreateGroup("dashboard-1", "Dashboard", LogGroupKind.Dashboard, fileA.Id);
        dashboard.Model.ParentGroupId = folder.Id;
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(folder.Model);
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(folder, dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.DuplicateGroupAsync(folder);

        var persisted = await groupRepo.GetAllAsync();
        var copiedFolder = persisted.Single(group => group.Name == "Folder Copy");
        var copiedDashboard = persisted.Single(group =>
            group.Name == "Dashboard" &&
            string.Equals(group.ParentGroupId, copiedFolder.Id, StringComparison.Ordinal));
        Assert.NotEqual(folder.Id, copiedFolder.Id);
        Assert.NotEqual(dashboard.Id, copiedDashboard.Id);
        Assert.Equal(new[] { fileA.Id }, copiedDashboard.FileIds);
    }

    [Fact]
    public async Task DuplicateGroupAsync_WhenStoredTopologyCycles_SkipsRepeatedSourceIds()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        var folder = CreateGroup("folder-1", "Folder", LogGroupKind.Branch);
        var dashboard = CreateGroup("dashboard-1", "Dashboard", LogGroupKind.Dashboard, fileA.Id);
        dashboard.Model.ParentGroupId = folder.Id;
        var loopBack = CreateGroup("folder-1", "Folder Loop", LogGroupKind.Branch);
        loopBack.Model.ParentGroupId = dashboard.Id;
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(folder.Model);
        await groupRepo.AddAsync(dashboard.Model);
        await groupRepo.AddAsync(loopBack.Model);

        var host = new DashboardWorkspaceHostStub(folder, dashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await service.DuplicateGroupAsync(folder).WaitAsync(TimeSpan.FromSeconds(2));

        var persisted = await groupRepo.GetAllAsync();
        var copiedFolder = persisted.Single(group => group.Name == "Folder Copy");
        var copiedDashboard = persisted.Single(group =>
            group.Name == "Dashboard" &&
            string.Equals(group.ParentGroupId, copiedFolder.Id, StringComparison.Ordinal));
        Assert.Equal(new[] { fileA.Id }, copiedDashboard.FileIds);
        Assert.DoesNotContain(persisted, group =>
            group.Name == "Folder Loop" &&
            string.Equals(group.ParentGroupId, copiedDashboard.Id, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RefreshAllMemberFilesAsync_UsesReferencedFileIdsWithoutLoadingFullRepository()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileUnused = new LogFileEntry { FilePath = @"C:\logs\unused.log" };
        var fileRepo = new TrackingLogFileRepository(fileA, fileB, fileUnused);
        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id);
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(dashboard.Model);

        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardActivationService(host, fileRepo, groupRepo);

        await service.RefreshAllMemberFilesAsync();

        Assert.Equal(0, fileRepo.GetAllCallCount);
        Assert.Equal(
            new[] { fileA.Id, fileB.Id }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            fileRepo.LastRequestedIds.OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Equal(
            new[] { fileA.Id, fileB.Id },
            dashboard.MemberFiles.Select(member => member.FileId).ToArray());
    }

    [Fact]
    public async Task PartialRefresh_WhenEarlierRefreshResumesAfterLaterSelectionChange_DoesNotRestoreStaleSelection()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(fileA);
        await fileRepo.AddAsync(fileB);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id);
        var host = new DashboardWorkspaceHostStub(dashboard);
        var existenceMapBuilder = new BlockingExistenceMapBuilder();
        var service = new DashboardActivationService(host, fileRepo, new StubLogGroupRepository(), existenceMapBuilder.InvokeAsync);

        var tabA = CreateTab(fileA.Id, fileA.FilePath, dashboard.Id);
        var tabB = CreateTab(fileB.Id, fileB.FilePath, dashboard.Id);
        host.Tabs.Add(tabA);
        host.Tabs.Add(tabB);
        host.SelectedTab = tabA;

        await service.RefreshAllMemberFilesAsync();
        service.UpdateSelectedMemberFileHighlights();
        existenceMapBuilder.EnableBlocking();

        var changedFilePaths = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [fileB.Id] = fileB.FilePath
        };

        var firstRefreshTask = service.RefreshMemberFilesForFileIdsAsync(changedFilePaths);
        await existenceMapBuilder.WaitForBlockedCallAsync();

        host.SelectedTab = tabB;
        service.UpdateSelectedMemberFileHighlights();

        var latestRefreshTask = service.RefreshMemberFilesForFileIdsAsync(changedFilePaths);
        Assert.False(latestRefreshTask.IsCompleted);
        Assert.True(dashboard.MemberFiles.Single(member => member.FileId == fileB.Id).IsActiveDisplayed);

        existenceMapBuilder.ReleaseBlockedCall();
        await Task.WhenAll(firstRefreshTask, latestRefreshTask).WaitAsync(TimeSpan.FromSeconds(5));

        var memberFile = dashboard.MemberFiles.Single(member => member.FileId == fileB.Id);
        Assert.True(memberFile.IsActiveDisplayed);
        Assert.False(memberFile.HasError);
    }

    [Fact]
    public async Task PartialRefresh_WhenEarlierOpenTabRefreshResumesAfterCloseRefresh_DoesNotRestoreClosedMember()
    {
        var file = new LogFileEntry { FilePath = @"C:\logs\member.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(file);

        var dashboard = CreateGroup("dashboard-1", "Dashboard", file.Id);
        var host = new DashboardWorkspaceHostStub(dashboard);
        var existenceMapBuilder = new BlockingExistenceMapBuilder();
        var service = new DashboardActivationService(host, fileRepo, new StubLogGroupRepository(), existenceMapBuilder.InvokeAsync);

        var tab = CreateTab(file.Id, file.FilePath, dashboard.Id);
        host.Tabs.Add(tab);
        host.SelectedTab = tab;

        await service.RefreshAllMemberFilesAsync();
        service.UpdateSelectedMemberFileHighlights();
        existenceMapBuilder.EnableBlocking();

        var changedFilePaths = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [file.Id] = file.FilePath
        };

        var firstRefreshTask = service.RefreshMemberFilesForFileIdsAsync(changedFilePaths);
        await existenceMapBuilder.WaitForBlockedCallAsync();

        host.Tabs.Remove(tab);
        host.SelectedTab = null;
        service.UpdateSelectedMemberFileHighlights();

        var latestRefreshTask = service.RefreshMemberFilesForFileIdsAsync(changedFilePaths);
        Assert.False(latestRefreshTask.IsCompleted);
        existenceMapBuilder.ReleaseBlockedCall();
        await Task.WhenAll(firstRefreshTask, latestRefreshTask).WaitAsync(TimeSpan.FromSeconds(5));

        var memberFile = Assert.Single(dashboard.MemberFiles);
        Assert.True(memberFile.HasError);
        Assert.False(memberFile.IsActiveDisplayed);
    }

    [Fact]
    public async Task RefreshAllMemberFilesAsync_WhenNewerTargetedRefreshCommitsFirst_PreservesTargetedMember()
    {
        var file = new LogFileEntry { FilePath = @"C:\logs\stored.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(file);
        var dashboard = CreateGroup("dashboard-1", "Dashboard", file.Id);
        var host = new DashboardWorkspaceHostStub(dashboard);
        var probeBuilder = new ControlledProbeMapBuilder(expectedCallCount: 2);
        var service = new DashboardActivationService(host, fileRepo, new StubLogGroupRepository(), probeBuilder.InvokeAsync);

        var fullRefresh = service.RefreshAllMemberFilesAsync();
        await probeBuilder.WaitForCallAsync(0);
        var targetedRefresh = service.RefreshMemberFilesForFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [file.Id] = @"C:\logs\targeted.log" });
        await probeBuilder.WaitForCallAsync(1);

        probeBuilder.CompleteCall(1, DashboardFileProbeResult.Found);
        await targetedRefresh;
        var targetedMember = Assert.Single(dashboard.MemberFiles);
        Assert.Equal(@"C:\logs\targeted.log", targetedMember.FilePath);

        probeBuilder.CompleteCall(0, DashboardFileProbeResult.Found);
        await fullRefresh;

        Assert.Same(targetedMember, Assert.Single(dashboard.MemberFiles));
    }

    [Fact]
    public async Task TargetedRefresh_WhenNewerFullRefreshCommitsFirst_DoesNotOverwriteFullResult()
    {
        var file = new LogFileEntry { FilePath = @"C:\logs\stored.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(file);
        var dashboard = CreateGroup("dashboard-1", "Dashboard", file.Id);
        var host = new DashboardWorkspaceHostStub(dashboard);
        var probeBuilder = new ControlledProbeMapBuilder(expectedCallCount: 2);
        var service = new DashboardActivationService(host, fileRepo, new StubLogGroupRepository(), probeBuilder.InvokeAsync);

        var targetedRefresh = service.RefreshMemberFilesForFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [file.Id] = @"C:\logs\stale-targeted.log" });
        await probeBuilder.WaitForCallAsync(0);
        var fullRefresh = service.RefreshAllMemberFilesAsync();
        await probeBuilder.WaitForCallAsync(1);

        probeBuilder.CompleteCall(1, DashboardFileProbeResult.Found);
        await fullRefresh;
        var fullMember = Assert.Single(dashboard.MemberFiles);
        Assert.Equal(file.FilePath, fullMember.FilePath);

        probeBuilder.CompleteCall(0, DashboardFileProbeResult.Found);
        await targetedRefresh;

        Assert.Same(fullMember, Assert.Single(dashboard.MemberFiles));
    }

    [Fact]
    public async Task TargetedRefresh_WhenSameFileRefreshesCompleteInReverseOrder_KeepsLatestResult()
    {
        var file = new LogFileEntry { FilePath = @"C:\logs\stored.log" };
        var dashboard = CreateGroup("dashboard-1", "Dashboard", file.Id);
        var host = new DashboardWorkspaceHostStub(dashboard);
        var probeBuilder = new ControlledProbeMapBuilder(expectedCallCount: 2);
        var service = new DashboardActivationService(
            host,
            new StubLogFileRepository(),
            new StubLogGroupRepository(),
            probeBuilder.InvokeAsync);

        var staleRefresh = service.RefreshMemberFilesForFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [file.Id] = @"C:\logs\stale.log" });
        await probeBuilder.WaitForCallAsync(0);
        var latestRefresh = service.RefreshMemberFilesForFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [file.Id] = @"C:\logs\latest.log" });
        await probeBuilder.WaitForCallAsync(1);

        probeBuilder.CompleteCall(1, DashboardFileProbeResult.Found);
        await latestRefresh;
        var latestMember = Assert.Single(dashboard.MemberFiles);

        probeBuilder.CompleteCall(0, DashboardFileProbeResult.Found);
        await staleRefresh;

        Assert.Same(latestMember, Assert.Single(dashboard.MemberFiles));
        Assert.Equal(@"C:\logs\latest.log", latestMember.FilePath);
    }

    [Fact]
    public async Task TargetedRefresh_WhenDisjointRefreshesCompleteInReverseOrder_CommitsBothResults()
    {
        var fileA = new LogFileEntry { FilePath = @"C:\logs\a.log" };
        var fileB = new LogFileEntry { FilePath = @"C:\logs\b.log" };
        var dashboard = CreateGroup("dashboard-1", "Dashboard", fileA.Id, fileB.Id);
        var host = new DashboardWorkspaceHostStub(dashboard);
        var probeBuilder = new ControlledProbeMapBuilder(expectedCallCount: 2);
        var service = new DashboardActivationService(
            host,
            new StubLogFileRepository(),
            new StubLogGroupRepository(),
            probeBuilder.InvokeAsync);

        var refreshA = service.RefreshMemberFilesForFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [fileA.Id] = @"C:\logs\a-latest.log" });
        await probeBuilder.WaitForCallAsync(0);
        var refreshB = service.RefreshMemberFilesForFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [fileB.Id] = @"C:\logs\b-latest.log" });
        await probeBuilder.WaitForCallAsync(1);

        probeBuilder.CompleteCall(1, DashboardFileProbeResult.Found);
        await refreshB;
        probeBuilder.CompleteCall(0, DashboardFileProbeResult.Found);
        await refreshA;

        Assert.Equal(
            new[] { @"C:\logs\a-latest.log", @"C:\logs\b-latest.log" },
            dashboard.MemberFiles.Select(member => member.FilePath).ToArray());
    }

    [Fact]
    public async Task TargetedRefresh_WithUnrelatedActiveModifier_DoesNotProbeOtherDashboards()
    {
        var file = new LogFileEntry { FilePath = @"C:\logs\stored.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(file);
        var dashboard = CreateGroup("dashboard-1", "Dashboard", file.Id);
        var host = new DashboardWorkspaceHostStub(dashboard);
        var other = CreateGroup("other", "Modified");
        host.Groups.Add(other);
        var checkedPaths = new List<string>();
        var service = new DashboardActivationService(host, fileRepo, new StubLogGroupRepository(), paths =>
        {
            checkedPaths.AddRange(paths.Values);
            return Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found));
        });
        await service.SetDashboardModifierAsync(other, 1, Array.Empty<ReplacementPattern>());
        await service.DrainMembershipRefreshAsync();
        checkedPaths.Clear();
        await service.RefreshMemberFilesForFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [file.Id] = file.FilePath });
        Assert.Equal(new[] { file.FilePath }, checkedPaths);
        Assert.Empty(other.MemberFiles);
    }

    [Fact]
    public async Task TargetedRefresh_WhenCancelledDuringProbe_DoesNotMutateMemberFiles()
    {
        var file = new LogFileEntry { FilePath = @"C:\logs\stored.log" };
        var dashboard = CreateGroup("dashboard-1", "Dashboard", file.Id);
        var existingMember = new GroupFileMemberViewModel(file.Id, "stored.log", file.FilePath, showFullPath: false);
        dashboard.ReplaceMemberFiles(new[] { existingMember });
        var host = new DashboardWorkspaceHostStub(dashboard);
        var probeBuilder = new ControlledProbeMapBuilder(expectedCallCount: 1);
        var service = new DashboardActivationService(
            host,
            new StubLogFileRepository(),
            new StubLogGroupRepository(),
            probeBuilder.InvokeAsync);
        using var cancellation = new CancellationTokenSource();

        var refresh = service.RefreshMemberFilesForFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { [file.Id] = @"C:\logs\changed.log" },
            cancellation.Token);
        await probeBuilder.WaitForCallAsync(0);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        Assert.Same(existingMember, Assert.Single(dashboard.MemberFiles));
        probeBuilder.CompleteCall(0, DashboardFileProbeResult.Found);
    }

    [Fact]
    public async Task TargetedRefresh_ForUntrackedFileId_DoesNotProbeOrChangeMembers()
    {
        var trackedFile = new LogFileEntry { FilePath = @"C:\logs\tracked.log" };
        var dashboard = CreateGroup("dashboard-1", "Dashboard", trackedFile.Id);
        var host = new DashboardWorkspaceHostStub(dashboard);
        var service = new DashboardActivationService(
            host,
            new StubLogFileRepository(),
            new StubLogGroupRepository(),
            _ => Task.FromException<Dictionary<string, DashboardFileProbeResult>>(
                new InvalidOperationException("Untracked files must not be probed.")));

        await service.RefreshMemberFilesForFileIdsAsync(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ad-hoc-file"] = @"C:\logs\ad-hoc.log"
            });

        Assert.Empty(dashboard.MemberFiles);
    }

    [Fact]
    public async Task ApplyImportedViewAsync_WhenReplaceFails_KeepsPersistedGroups()
    {
        var existingEntry = new LogFileEntry { FilePath = @"C:\logs\kept.log" };
        var fileRepo = new StubLogFileRepository();
        await fileRepo.AddAsync(existingEntry);

        var currentDashboard = CreateGroup("dashboard-1", "Current Dashboard", existingEntry.Id);
        var groupRepo = new RecordingLogGroupRepository
        {
            OnReplaceAllAsync = _ => throw new IOException("replace failed")
        };
        await groupRepo.AddAsync(currentDashboard.Model);

        var host = new DashboardWorkspaceHostStub(currentDashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await Assert.ThrowsAsync<IOException>(() => service.ApplyImportedViewAsync(new ViewExport
        {
            Groups = new List<ViewExportGroup>
            {
                new()
                {
                    Id = "imported-dashboard",
                    Name = "Imported Dashboard",
                    Kind = LogGroupKind.Dashboard,
                    SortOrder = 0,
                    FilePaths = new List<string> { @"C:\logs\new.log" }
                }
            }
        }));

        var persistedGroups = await groupRepo.GetAllAsync();
        Assert.Equal(new[] { "Current Dashboard" }, persistedGroups.Select(group => group.Name).ToArray());
        Assert.Equal(new[] { "Current Dashboard" }, host.Groups.Select(group => group.Name).ToArray());
        var catalog = await fileRepo.GetByPathsAsync(new[] { existingEntry.FilePath, @"C:\logs\new.log" });
        Assert.Contains(existingEntry.FilePath, catalog.Keys);
        Assert.DoesNotContain(@"C:\logs\new.log", catalog.Keys);
    }

    [Fact]
    public async Task ApplyImportedViewAsync_WhenInputIsInvalid_FailsBeforeCatalogOrGroupWrites()
    {
        const string invalidImportPath = @"C:\logs\must-not-register.log";
        var fileRepo = new StubLogFileRepository();
        var groupRepo = new RecordingLogGroupRepository();
        var service = new DashboardWorkspaceService(
            new DashboardWorkspaceHostStub(),
            fileRepo,
            groupRepo);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.ApplyImportedViewAsync(new ViewExport
        {
            Groups = new List<ViewExportGroup>
            {
                new()
                {
                    Id = "invalid-dashboard",
                    Name = "Invalid Dashboard",
                    Kind = (LogGroupKind)999,
                    FilePaths = new List<string> { invalidImportPath }
                }
            }
        }));

        Assert.Equal(0, groupRepo.ReplaceAllCallCount);
        Assert.Empty(await fileRepo.GetByPathsAsync(new[] { invalidImportPath }));
    }

    [Fact]
    public async Task ApplyImportedViewAsync_WhenNewCatalogEntryIsAdoptedByOpenTab_DoesNotDeleteItDuringRollback()
    {
        const string importedPath = @"C:\logs\new.log";
        var fileRepo = new StubLogFileRepository();
        var currentDashboard = CreateGroup("dashboard-1", "Current Dashboard");
        var groupRepo = new RecordingLogGroupRepository();
        await groupRepo.AddAsync(currentDashboard.Model);
        var host = new DashboardWorkspaceHostStub(currentDashboard);
        groupRepo.OnReplaceAllAsync = groups =>
        {
            var importedFileId = Assert.Single(Assert.Single(groups).FileIds);
            host.Tabs.Add(CreateTab(importedFileId, importedPath));
            throw new IOException("replace failed");
        };
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        await Assert.ThrowsAsync<IOException>(() => service.ApplyImportedViewAsync(new ViewExport
        {
            Groups = new List<ViewExportGroup>
            {
                new()
                {
                    Id = "imported-dashboard",
                    Name = "Imported Dashboard",
                    Kind = LogGroupKind.Dashboard,
                    FilePaths = new List<string> { importedPath }
                }
            }
        }));

        var catalog = await fileRepo.GetByPathsAsync(new[] { importedPath });
        var retainedEntry = Assert.Single(catalog).Value;
        Assert.Equal(retainedEntry.Id, Assert.Single(host.Tabs).FileId);
    }

    [Fact]
    public async Task ApplyImportedViewAsync_WhenReplacementAndCatalogCleanupFail_SurfacesBothErrorsAndKeepsLiveState()
    {
        const string importedPath = @"C:\logs\new.log";
        var fileRepo = new FailingBatchDeleteLogFileRepository();
        var currentDashboard = CreateGroup("dashboard-1", "Current Dashboard");
        var groupRepo = new RecordingLogGroupRepository
        {
            OnReplaceAllAsync = _ => throw new IOException("replace failed")
        };
        await groupRepo.AddAsync(currentDashboard.Model);
        var host = new DashboardWorkspaceHostStub(currentDashboard);
        var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

        var exception = await Assert.ThrowsAsync<AggregateException>(() => service.ApplyImportedViewAsync(new ViewExport
        {
            Groups = new List<ViewExportGroup>
            {
                new()
                {
                    Id = "imported-dashboard",
                    Name = "Imported Dashboard",
                    Kind = LogGroupKind.Dashboard,
                    FilePaths = new List<string> { importedPath }
                }
            }
        }));

        var messages = exception.Flatten().InnerExceptions.Select(error => error.Message).ToArray();
        Assert.Contains("replace failed", messages);
        Assert.Contains("catalog cleanup failed", messages);
        Assert.Same(currentDashboard, Assert.Single(host.Groups));
        Assert.Equal("Current Dashboard", Assert.Single(await groupRepo.GetAllAsync()).Name);
        Assert.Contains(importedPath, (await fileRepo.GetByPathsAsync(new[] { importedPath })).Keys);
    }

    [Fact]
    public async Task ImportAndApplyImportedViewAsync_UsesStoredCopyAfterOriginalFileIsRemoved()
    {
        var storageRoot = Path.Combine(Path.GetTempPath(), "WeezTailDashboardImportStorage_" + Guid.NewGuid().ToString("N")[..8]);
        var sourceRoot = Path.Combine(Path.GetTempPath(), "WeezTailDashboardImportSource_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(storageRoot);
        Directory.CreateDirectory(sourceRoot);

        using var appPathsScope = AppPaths.BeginTestScope(rootPath: storageRoot);

        try
        {
            var sourcePath = Path.Combine(sourceRoot, "incoming-view.json");
            await File.WriteAllTextAsync(
                sourcePath,
                JsonSerializer.Serialize(new ViewExport
                {
                    Groups = new List<ViewExportGroup>
                    {
                        new()
                        {
                            Id = "dashboard-1",
                            Name = "Imported Dashboard",
                            Kind = LogGroupKind.Dashboard,
                            SortOrder = 0
                        }
                    }
                }));

            var fileRepo = new StubLogFileRepository();
            var groupRepo = new RecordingLogGroupRepository
            {
                ImportResult = new ViewExport
                {
                    Groups = new List<ViewExportGroup>
                    {
                        new()
                        {
                            Id = "dashboard-1",
                            Name = "Imported Dashboard",
                            Kind = LogGroupKind.Dashboard,
                            SortOrder = 0
                        }
                    }
                }
            };
            var host = new DashboardWorkspaceHostStub();
            var service = new DashboardWorkspaceService(host, fileRepo, groupRepo);

            var importedView = await service.ImportViewAsync(sourcePath);
            Assert.NotNull(importedView);

            var storedPath = Path.Combine(AppPaths.ViewsDirectory, Path.GetFileName(sourcePath));
            var tempPath = storedPath + ".importing";
            Assert.False(File.Exists(storedPath));
            Assert.True(File.Exists(tempPath));

            File.Delete(sourcePath);

            await service.ApplyImportedViewAsync(importedView!);

            Assert.True(File.Exists(storedPath));
            Assert.False(File.Exists(tempPath));
            Assert.False(File.Exists(sourcePath));

            var persistedGroups = await groupRepo.GetAllAsync();
            Assert.Single(persistedGroups);
            Assert.Equal("Imported Dashboard", persistedGroups[0].Name);
            Assert.Equal(storedPath, groupRepo.LastImportPath);
            Assert.Equal(new[] { "Imported Dashboard" }, host.Groups.Select(group => group.Name).ToArray());
        }
        finally
        {
            if (Directory.Exists(sourceRoot))
                Directory.Delete(sourceRoot, recursive: true);

            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ImportViewAsync_WhenRepositoryReturnsNull_DeletesImportingFileAndKeepsStoredView()
    {
        await RunFailedImportCleanupTestAsync(
            new RecordingLogGroupRepository
            {
                ImportResult = null
            },
            ex => Assert.Contains("could not be read", ex.Message, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ImportViewAsync_WhenRepositoryThrowsInvalidData_DeletesImportingFileAndKeepsStoredView()
    {
        await RunFailedImportCleanupTestAsync(
            new RecordingLogGroupRepository
            {
                OnImportViewAsync = _ => throw new InvalidDataException("invalid import")
            },
            ex => Assert.Equal("invalid import", ex.Message));
    }

    [Fact]
    public async Task ImportViewAsync_WhenImportedTopologyIsInvalid_DeletesImportingFileAndKeepsStoredView()
    {
        await RunFailedImportCleanupTestAsync(
            new RecordingLogGroupRepository
            {
                ImportResult = new ViewExport
                {
                    Groups = new List<ViewExportGroup>
                    {
                        new()
                        {
                            Id = "branch-1",
                            Name = "Invalid Folder",
                            Kind = LogGroupKind.Branch,
                            SortOrder = 0,
                            FilePaths = new List<string> { @"C:\logs\should-not-import.log" }
                        }
                    }
                }
            },
            ex => Assert.Contains("cannot own file paths", ex.Message, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RebuildGroupsCollection_WhileFilterActive_PreservesPreFilterExpansionSnapshot()
    {
        var host = new DashboardWorkspaceHostStub();
        var service = new DashboardWorkspaceService(host, new StubLogFileRepository(), new RecordingLogGroupRepository());
        var groups = new List<LogGroup>
        {
            new()
            {
                Id = "folder-1",
                Name = "Payments",
                Kind = LogGroupKind.Branch,
                SortOrder = 0
            },
            new()
            {
                Id = "dashboard-1",
                Name = "Payroll",
                Kind = LogGroupKind.Dashboard,
                ParentGroupId = "folder-1",
                SortOrder = 0
            }
        };

        service.RebuildGroupsCollection(groups);
        var folder = host.Groups.Single(group => group.Id == "folder-1");
        folder.IsExpanded = false;

        host.DashboardTreeFilter = "pay";
        service.ApplyDashboardTreeFilter();
        Assert.True(folder.IsExpanded);

        service.RebuildGroupsCollection(groups);
        folder = host.Groups.Single(group => group.Id == "folder-1");
        Assert.True(folder.IsExpanded);

        host.DashboardTreeFilter = string.Empty;
        service.ApplyDashboardTreeFilter();

        folder = host.Groups.Single(group => group.Id == "folder-1");
        Assert.False(folder.IsExpanded);
    }

    [Fact]
    public void RebuildGroupsCollection_NestedGroups_PreservesFlattenedSortOrderAndDepth()
    {
        var host = new DashboardWorkspaceHostStub();
        var service = new DashboardWorkspaceService(host, new StubLogFileRepository(), new RecordingLogGroupRepository());
        var groups = new List<LogGroup>
        {
            new()
            {
                Id = "dashboard-root",
                Name = "Root Dashboard",
                Kind = LogGroupKind.Dashboard,
                SortOrder = 1
            },
            new()
            {
                Id = "dashboard-child-b",
                Name = "Child B",
                Kind = LogGroupKind.Dashboard,
                ParentGroupId = "folder-root",
                SortOrder = 1
            },
            new()
            {
                Id = "folder-root",
                Name = "Root Folder",
                Kind = LogGroupKind.Branch,
                SortOrder = 0
            },
            new()
            {
                Id = "dashboard-grandchild",
                Name = "Grandchild",
                Kind = LogGroupKind.Dashboard,
                ParentGroupId = "folder-child",
                SortOrder = 0
            },
            new()
            {
                Id = "folder-child",
                Name = "Child Folder",
                Kind = LogGroupKind.Branch,
                ParentGroupId = "folder-root",
                SortOrder = 0
            }
        };

        service.RebuildGroupsCollection(groups);

        Assert.Equal(
            new[] { "folder-root", "folder-child", "dashboard-grandchild", "dashboard-child-b", "dashboard-root" },
            host.Groups.Select(group => group.Id).ToArray());
        Assert.Equal(
            new[] { 0, 1, 2, 1, 0 },
            host.Groups.Select(group => group.Depth).ToArray());
    }

    private static LogGroupViewModel CreateGroup(string id, string name, params string[] fileIds)
        => CreateGroup(id, name, LogGroupKind.Dashboard, fileIds);

    private static LogGroupViewModel CreateGroup(string id, string name, LogGroupKind kind, params string[] fileIds)
    {
        return new LogGroupViewModel(
            new LogGroup
            {
                Id = id,
                Name = name,
                Kind = kind,
                FileIds = fileIds.ToList()
            },
            _ => Task.CompletedTask);
    }

    private static LogTabViewModel CreateTab(string fileId, string filePath, string? scopeDashboardId = null)
    {
        return new LogTabViewModel(
            fileId,
            filePath,
            new StubLogReaderService(),
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings(),
            skipInitialEncodingResolution: true,
            sessionRegistry: null,
            initialEncoding: FileEncoding.Auto,
            scopeDashboardId: scopeDashboardId);
    }

    private static async Task RunFailedImportCleanupTestAsync(
        RecordingLogGroupRepository groupRepo,
        Action<InvalidDataException> assertException)
    {
        var storageRoot = Path.Combine(Path.GetTempPath(), "WeezTailDashboardImportStorage_" + Guid.NewGuid().ToString("N")[..8]);
        var sourceRoot = Path.Combine(Path.GetTempPath(), "WeezTailDashboardImportSource_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(storageRoot);
        Directory.CreateDirectory(sourceRoot);

        using var appPathsScope = AppPaths.BeginTestScope(rootPath: storageRoot);

        try
        {
            var currentDashboard = CreateGroup("dashboard-1", "Current Dashboard");
            await groupRepo.AddAsync(currentDashboard.Model);

            var sourcePath = Path.Combine(sourceRoot, "incoming-view.json");
            await File.WriteAllTextAsync(sourcePath, "{}");
            var storedPath = Path.Combine(AppPaths.ViewsDirectory, Path.GetFileName(sourcePath));
            AppPaths.EnsureDirectory(AppPaths.ViewsDirectory);
            await File.WriteAllTextAsync(storedPath, "existing stored view");

            var host = new DashboardWorkspaceHostStub(currentDashboard);
            var service = new DashboardWorkspaceService(host, new StubLogFileRepository(), groupRepo);

            var ex = await Assert.ThrowsAsync<InvalidDataException>(() => service.ImportViewAsync(sourcePath));
            assertException(ex);

            Assert.Equal("existing stored view", await File.ReadAllTextAsync(storedPath));
            Assert.False(File.Exists(storedPath + ".importing"));
            Assert.Equal(storedPath + ".importing", groupRepo.LastImportPath);

            var persistedGroups = await groupRepo.GetAllAsync();
            var persistedGroup = Assert.Single(persistedGroups);
            Assert.Equal("Current Dashboard", persistedGroup.Name);
            Assert.Equal(new[] { "Current Dashboard" }, host.Groups.Select(group => group.Name).ToArray());
        }
        finally
        {
            if (Directory.Exists(sourceRoot))
                Directory.Delete(sourceRoot, recursive: true);

            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    private sealed class DashboardWorkspaceHostStub : IDashboardWorkspaceHost
    {
        public DashboardWorkspaceHostStub(params LogGroupViewModel[] groups)
        {
            foreach (var group in groups)
                Groups.Add(group);
        }

        public Task<TabWorkspaceService.PreparedTabOpen?> CreateDashboardPlaceholderAsync(DashboardOpenTarget target, string dashboardId, CancellationToken ct)
            => throw new NotSupportedException("This fixture does not load dashboard files.");

        public Task CompleteDashboardPlaceholderAsync(TabWorkspaceService.PreparedTabOpen prepared, CancellationToken ct)
            => throw new NotSupportedException("This fixture does not load dashboard files.");

        public ObservableCollection<LogGroupViewModel> Groups { get; } = new();

        public ObservableCollection<LogTabViewModel> Tabs { get; } = new();

        public LogTabViewModel? SelectedTab { get; set; }

        public bool ShowFullPathsInDashboard { get; set; }

        public string? ActiveDashboardId { get; set; }

        public string DashboardTreeFilter { get; set; } = string.Empty;

        public bool IsDashboardLoading { get; set; }

        public string DashboardLoadingStatusText { get; set; } = string.Empty;

        public int DashboardLoadDepth { get; set; }

        public int NotifyFilteredTabsChangedCallCount { get; private set; }

        public void NotifyFilteredTabsChanged()
        {
            NotifyFilteredTabsChangedCallCount++;
        }

        public void NotifyScopeMetadataChanged()
        {
        }

        public void EnsureSelectedTabInCurrentScope()
        {
        }

        public void ExitDashboardScopeIfCurrentDashboardFinishedEmpty(string dashboardId)
        {
        }

        public void BeginTabCollectionNotificationSuppression()
        {
        }

        public Task EndTabCollectionNotificationSuppressionAsync()
        {
            return Task.CompletedTask;
        }

        public Task OpenFilePathInScopeAsync(
            string filePath,
            string? scopeDashboardId,
            bool reloadIfLoadError = false,
            bool activateTab = true,
            bool deferVisibilityRefresh = false,
            CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        public Task<TabWorkspaceService.PreparedTabOpen?> PrepareDashboardFileOpenAsync(
            string filePath,
            string scopeDashboardId,
            CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        public Task FinalizeDashboardFileOpenAsync(
            TabWorkspaceService.PreparedTabOpen preparedTab,
            CancellationToken ct = default)
        {
            throw new NotSupportedException();
        }

        public LogTabViewModel? FindTabInScope(string filePath, string? scopeDashboardId)
        {
            return Tabs.FirstOrDefault(tab =>
                string.Equals(tab.FilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(tab.ScopeDashboardId, scopeDashboardId, StringComparison.Ordinal));
        }
    }

    private sealed class RecordingLogGroupRepository : ILogGroupRepository
    {
        private readonly List<LogGroup> _groups = new();

        public ViewExport? ImportResult { get; set; }
        public string? LastImportPath { get; private set; }
        public int UpdateCallCount { get; private set; }
        public int ReplaceAllCallCount { get; private set; }

        public Func<string, Task<ViewExport?>>? OnImportViewAsync { get; set; }

        public Func<IReadOnlyList<LogGroup>, Task>? OnReplaceAllAsync { get; set; }

        public Func<string, Task>? OnDeleteAsync { get; set; }

        public Task<List<LogGroup>> GetAllAsync() => Task.FromResult(_groups.ToList());

        public Task<LogGroup?> GetByIdAsync(string id)
            => Task.FromResult(_groups.FirstOrDefault(group => group.Id == id));

        public Task AddAsync(LogGroup group)
        {
            _groups.Add(Clone(group));
            return Task.CompletedTask;
        }

        public async Task ReplaceAllAsync(IReadOnlyList<LogGroup> groups)
        {
            ReplaceAllCallCount++;
            if (OnReplaceAllAsync != null)
                await OnReplaceAllAsync(groups);

            _groups.Clear();
            _groups.AddRange(groups.Select(Clone));
        }

        public Task UpdateAsync(LogGroup group)
        {
            UpdateCallCount++;
            var index = _groups.FindIndex(existing => existing.Id == group.Id);
            if (index >= 0)
                _groups[index] = Clone(group);

            return Task.CompletedTask;
        }

        public async Task DeleteAsync(string id)
        {
            if (OnDeleteAsync != null)
                await OnDeleteAsync(id);

            _groups.RemoveAll(group => group.Id == id);
        }

        public Task ReorderAsync(List<string> orderedIds) => Task.CompletedTask;

        public Task ExportViewAsync(string exportPath) => Task.CompletedTask;

        public Task<ViewExport?> ImportViewAsync(string importPath)
        {
            LastImportPath = importPath;
            if (OnImportViewAsync != null)
                return OnImportViewAsync(importPath);

            return Task.FromResult(ImportResult);
        }

        private static LogGroup Clone(LogGroup group)
        {
            return new LogGroup
            {
                Id = group.Id,
                Name = group.Name,
                SortOrder = group.SortOrder,
                ParentGroupId = group.ParentGroupId,
                Kind = group.Kind,
                FileIds = group.FileIds.ToList()
            };
        }
    }

    private sealed class BlockingExistenceMapBuilder
    {
        private readonly TaskCompletionSource<bool> _blockedCallStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseBlockedCall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;

        public bool BlockingEnabled { get; private set; }

        public void EnableBlocking() => BlockingEnabled = true;

        public Task WaitForBlockedCallAsync() => _blockedCallStarted.Task;

        public void ReleaseBlockedCall() => _releaseBlockedCall.TrySetResult(true);

        public async Task<Dictionary<string, bool>> InvokeAsync(IReadOnlyDictionary<string, string> fileIdToPath)
        {
            if (BlockingEnabled && Interlocked.Increment(ref _callCount) == 1)
            {
                _blockedCallStarted.TrySetResult(true);
                await _releaseBlockedCall.Task;
            }

            return fileIdToPath.ToDictionary(
                kvp => kvp.Key,
                _ => false,
                StringComparer.Ordinal);
        }
    }

    [Fact]
    public async Task ApplyImportedViewAsync_WhenDashboardReplacementFails_RestoresPriorStoredViewAndPendingRetry()
    {
        var storageRoot = Path.Combine(Path.GetTempPath(), "WeezTailDashboardImportRollback_" + Guid.NewGuid().ToString("N")[..8]);
        var sourceRoot = Path.Combine(Path.GetTempPath(), "WeezTailDashboardImportRollbackSource_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(storageRoot);
        Directory.CreateDirectory(sourceRoot);
        using var appPathsScope = AppPaths.BeginTestScope(rootPath: storageRoot);

        try
        {
            var priorExport = new ViewExport
            {
                Groups = new List<ViewExportGroup>
                {
                    new() { Id = "prior", Name = "Prior Dashboard", Kind = LogGroupKind.Dashboard }
                }
            };
            var importedExport = new ViewExport
            {
                Groups = new List<ViewExportGroup>
                {
                    new() { Id = "imported", Name = "Imported Dashboard", Kind = LogGroupKind.Dashboard }
                }
            };
            var sourcePath = Path.Combine(sourceRoot, "incoming-view.json");
            var storedPath = Path.Combine(AppPaths.ViewsDirectory, Path.GetFileName(sourcePath));
            Directory.CreateDirectory(Path.GetDirectoryName(storedPath)!);
            var priorJson = JsonSerializer.Serialize(priorExport);
            var importedJson = JsonSerializer.Serialize(importedExport);
            await File.WriteAllTextAsync(storedPath, priorJson);
            await File.WriteAllTextAsync(sourcePath, importedJson);

            var groupRepo = new RecordingLogGroupRepository
            {
                ImportResult = importedExport,
                OnReplaceAllAsync = _ => throw new IOException("replace failed")
            };
            var currentDashboard = CreateGroup("dashboard-1", "Current Dashboard");
            await groupRepo.AddAsync(currentDashboard.Model);
            var host = new DashboardWorkspaceHostStub(currentDashboard);
            var service = new DashboardWorkspaceService(host, new StubLogFileRepository(), groupRepo);
            var importedView = Assert.IsType<ImportedView>(await service.ImportViewAsync(sourcePath));

            await Assert.ThrowsAsync<IOException>(() => service.ApplyImportedViewAsync(importedView));

            Assert.Equal(priorJson, await File.ReadAllTextAsync(storedPath));
            Assert.NotNull(importedView.PendingPath);
            Assert.True(File.Exists(importedView.PendingPath));
            Assert.Equal(importedJson, await File.ReadAllTextAsync(importedView.PendingPath!));
            Assert.Equal("Current Dashboard", Assert.Single(host.Groups).Name);

            groupRepo.OnReplaceAllAsync = null;
            await service.ApplyImportedViewAsync(importedView);

            Assert.Equal(importedJson, await File.ReadAllTextAsync(storedPath));
            Assert.False(File.Exists(importedView.PendingPath));
            Assert.Equal("Imported Dashboard", Assert.Single(host.Groups).Name);
        }
        finally
        {
            if (Directory.Exists(sourceRoot))
                Directory.Delete(sourceRoot, recursive: true);
            if (Directory.Exists(storageRoot))
                Directory.Delete(storageRoot, recursive: true);
        }
    }

    private sealed class ControlledProbeMapBuilder
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource<bool>[] _callStarted;
        private readonly TaskCompletionSource<Dictionary<string, DashboardFileProbeResult>>[] _callResults;
        private readonly IReadOnlyDictionary<string, string>?[] _callArguments;
        private int _callCount;

        public ControlledProbeMapBuilder(int expectedCallCount)
        {
            _callStarted = Enumerable.Range(0, expectedCallCount)
                .Select(_ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            _callResults = Enumerable.Range(0, expectedCallCount)
                .Select(_ => new TaskCompletionSource<Dictionary<string, DashboardFileProbeResult>>(TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
            _callArguments = new IReadOnlyDictionary<string, string>?[expectedCallCount];
        }

        public Task WaitForCallAsync(int callIndex)
            => _callStarted[callIndex].Task.WaitAsync(TimeSpan.FromSeconds(2));

        public Task<Dictionary<string, DashboardFileProbeResult>> InvokeAsync(
            IReadOnlyDictionary<string, string> fileIdToPath)
        {
            var callIndex = Interlocked.Increment(ref _callCount) - 1;
            if (callIndex >= _callResults.Length)
                throw new InvalidOperationException("Received more file-probe calls than the test expected.");

            lock (_gate)
            {
                _callArguments[callIndex] = fileIdToPath.ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value,
                    StringComparer.Ordinal);
            }

            _callStarted[callIndex].TrySetResult(true);
            return _callResults[callIndex].Task;
        }

        public void CompleteCall(int callIndex, DashboardFileProbeResult result)
        {
            IReadOnlyDictionary<string, string> arguments;
            lock (_gate)
            {
                arguments = _callArguments[callIndex]
                    ?? throw new InvalidOperationException("The file-probe call has not started.");
            }

            _callResults[callIndex].TrySetResult(arguments.ToDictionary(
                entry => entry.Key,
                _ => result,
                StringComparer.Ordinal));
        }
    }

    private sealed class TrackingLogFileRepository : ILogFileRepository
    {
        private readonly List<LogFileEntry> _entries;

        public TrackingLogFileRepository(params LogFileEntry[] entries)
        {
            _entries = entries.ToList();
        }

        public int GetAllCallCount { get; private set; }

        public IReadOnlyList<string> LastRequestedIds { get; private set; } = Array.Empty<string>();

        public Task<List<LogFileEntry>> GetAllAsync()
        {
            GetAllCallCount++;
            return Task.FromResult(_entries.ToList());
        }

        public Task<IReadOnlyDictionary<string, LogFileEntry>> GetByIdsAsync(IEnumerable<string> ids)
        {
            var requestedIds = ids
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            LastRequestedIds = requestedIds;

            var requestedIdSet = requestedIds.ToHashSet(StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyDictionary<string, LogFileEntry>>(
                _entries
                    .Where(entry => requestedIdSet.Contains(entry.Id))
                    .ToDictionary(entry => entry.Id, StringComparer.Ordinal));
        }

        public Task<IReadOnlyDictionary<string, LogFileEntry>> GetByPathsAsync(IEnumerable<string> filePaths)
        {
            var pathSet = filePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Task.FromResult<IReadOnlyDictionary<string, LogFileEntry>>(
                _entries
                    .Where(entry => pathSet.Contains(entry.FilePath))
                    .ToDictionary(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase));
        }

        public Task<IReadOnlyDictionary<string, LogFileEntry>> GetOrCreateByPathsAsync(IEnumerable<string> filePaths)
            => throw new NotSupportedException();

        public Task<LogFileRegistrationBatch> RegisterByPathsAsync(IEnumerable<string> filePaths)
            => throw new NotSupportedException();

        public Task<LogFileEntry> GetOrCreateByPathAsync(string filePath, DateTime? lastOpenedAtUtc = null)
            => throw new NotSupportedException();

        public Task AddAsync(LogFileEntry entry)
        {
            _entries.Add(entry);
            return Task.CompletedTask;
        }

        public Task UpdateDisplayNamesAsync(IReadOnlyDictionary<string, string?> names)

            => LogFileRepositoryStubOperations.UpdateDisplayNamesAsync(this, names);


        public Task UpdateAsync(LogFileEntry entry) => Task.CompletedTask;

        public Task DeleteAsync(string id)
        {
            _entries.RemoveAll(entry => string.Equals(entry.Id, id, StringComparison.Ordinal));
            return Task.CompletedTask;
        }

        public Task DeleteByIdsAsync(IEnumerable<string> ids)
            => throw new NotSupportedException();
    }

    private sealed class FailingBatchDeleteLogFileRepository : ILogFileRepository
    {
        private readonly StubLogFileRepository _inner = new();

        public Task<List<LogFileEntry>> GetAllAsync() => _inner.GetAllAsync();

        public Task<IReadOnlyDictionary<string, LogFileEntry>> GetByIdsAsync(IEnumerable<string> ids)
            => _inner.GetByIdsAsync(ids);

        public Task<IReadOnlyDictionary<string, LogFileEntry>> GetByPathsAsync(IEnumerable<string> filePaths)
            => _inner.GetByPathsAsync(filePaths);

        public Task<IReadOnlyDictionary<string, LogFileEntry>> GetOrCreateByPathsAsync(IEnumerable<string> filePaths)
            => _inner.GetOrCreateByPathsAsync(filePaths);

        public Task<LogFileRegistrationBatch> RegisterByPathsAsync(IEnumerable<string> filePaths)
            => _inner.RegisterByPathsAsync(filePaths);

        public Task<LogFileEntry> GetOrCreateByPathAsync(string filePath, DateTime? lastOpenedAtUtc = null)
            => _inner.GetOrCreateByPathAsync(filePath, lastOpenedAtUtc);

        public Task AddAsync(LogFileEntry entry) => _inner.AddAsync(entry);

        public Task UpdateDisplayNamesAsync(IReadOnlyDictionary<string, string?> names)

            => LogFileRepositoryStubOperations.UpdateDisplayNamesAsync(this, names);


        public Task UpdateAsync(LogFileEntry entry) => _inner.UpdateAsync(entry);

        public Task DeleteAsync(string id) => _inner.DeleteAsync(id);

        public Task DeleteByIdsAsync(IEnumerable<string> ids)
            => throw new IOException("catalog cleanup failed");
    }
}
